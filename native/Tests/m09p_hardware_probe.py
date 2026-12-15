"""Short hardware MFT diagnostic. Requires the test-only PyAV package."""

import ctypes
import hashlib
import json
import os
from pathlib import Path
import statistics
import subprocess
import sys
import threading
import time
import uuid
from ctypes import wintypes
from fractions import Fraction

import av


WIDTH, HEIGHT, FPS = 2560, 1440, 60
FRAMES = 240


def hardware_candidates():
    guid_type = ctypes.c_ubyte * 16

    def guid(value):
        return guid_type.from_buffer_copy(uuid.UUID(value).bytes_le)

    class MediaType(ctypes.Structure):
        _fields_ = [("major", guid_type), ("subtype", guid_type)]

    mf = ctypes.WinDLL("mfplat")
    ole = ctypes.WinDLL("ole32")
    if ole.CoInitializeEx(None, 0) < 0:
        raise RuntimeError("CoInitializeEx failed")
    try:
        if mf.MFStartup(0x20070, 0) < 0:
            raise RuntimeError("MFStartup failed")
        try:
            video = guid("73646976-0000-0010-8000-00aa00389b71")
            source = MediaType(video, guid("3231564e-0000-0010-8000-00aa00389b71"))
            target = MediaType(video, guid("34363248-0000-0010-8000-00aa00389b71"))
            category = guid("f79eac7d-e545-4387-bdee-d647d7bde42a")
            friendly_name = guid("314ffbae-5b41-4c95-9c19-4e7d586face3")
            entries = ctypes.POINTER(ctypes.c_void_p)()
            count = wintypes.DWORD()
            # Windows x64 passes the by-value GUID indirectly.
            hr = mf.MFTEnumEx(ctypes.byref(category), 0x44, ctypes.byref(source),
                             ctypes.byref(target), ctypes.byref(entries), ctypes.byref(count))
            if hr < 0:
                raise RuntimeError(f"MFTEnumEx 0x{hr & 0xFFFFFFFF:08X}")
            names = []
            try:
                for entry in range(count.value):
                    instance = entries[entry]
                    table = ctypes.cast(instance, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p)))[0]
                    get_name = ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.c_void_p, ctypes.c_void_p,
                                                 ctypes.POINTER(ctypes.c_wchar_p), ctypes.POINTER(wintypes.UINT))
                    value, size = ctypes.c_wchar_p(), wintypes.UINT()
                    if get_name(table[13])(instance, friendly_name, ctypes.byref(value), ctypes.byref(size)) >= 0:
                        names.append(value.value)
                        ole.CoTaskMemFree(value)
            finally:
                for entry in range(count.value):
                    instance = entries[entry]
                    table = ctypes.cast(instance, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p)))[0]
                    ctypes.WINFUNCTYPE(ctypes.c_ulong, ctypes.c_void_p)(table[2])(instance)
                ole.CoTaskMemFree(entries)
            return names
        finally:
            mf.MFShutdown()
    finally:
        ole.CoUninitialize()


def summarize(samples):
    return {"mean_ms": round(statistics.mean(samples) * 1000, 3),
            "p95_ms": round(sorted(samples)[int((len(samples) - 1) * .95)] * 1000, 3)}


def benchmark(rate, folder):
    command = [str(Path(os.environ["SystemRoot"]) / "System32" / "nvidia-smi.exe"),
               "--query-gpu=utilization.gpu,utilization.encoder", "--format=csv,noheader,nounits"]
    gpu = []
    done = threading.Event()

    def sample_gpu():
        while not done.is_set():
            try:
                row = subprocess.check_output(command, creationflags=subprocess.CREATE_NO_WINDOW,
                                              text=True, timeout=2).splitlines()[0]
                gpu.append(tuple(map(int, row.split(","))))
            except (OSError, ValueError, subprocess.SubprocessError):
                return
            done.wait(.35)

    bgra = av.VideoFrame(WIDTH, HEIGHT, "bgra")
    row = bytes(pixel for x in range(WIDTH) for pixel in ((x * 7) % 256, (x * 11) % 256, x % 256, 255))
    colors = [bytearray(row * HEIGHT), bytearray(row[::-1] * HEIGHT)]
    converted = []
    conversion = []
    for data in colors:
        bgra.planes[0].update(data)
        start = time.perf_counter()
        converted.append(bgra.reformat(format="nv12"))
        conversion.append(time.perf_counter() - start)
    encoder = av.CodecContext.create("h264_mf", "w")
    encoder.width, encoder.height, encoder.pix_fmt = WIDTH, HEIGHT, "nv12"
    encoder.framerate, encoder.time_base = Fraction(FPS), Fraction(1, FPS)
    encoder.bit_rate, encoder.gop_size = rate * 1_000_000, FPS * 2
    encoder.options = {"hw_encoding": "1", "rate_control": "cbr"}
    encoder.open()
    packets = []
    copies, encodes = [], []
    gpu_thread = threading.Thread(target=sample_gpu)
    gpu_thread.start()
    cpu_start = time.process_time()
    start = time.perf_counter()
    try:
        for index in range(FRAMES):
            target = start + index / FPS
            if target > time.perf_counter():
                time.sleep(target - time.perf_counter())
            when = time.perf_counter()
            source = converted[index % 2]
            frame = av.VideoFrame(WIDTH, HEIGHT, "nv12")
            for dest, original in zip(frame.planes, source.planes):
                dest.update(memoryview(original))
            # The first sixteen luma rows encode a distinct binary frame number.
            plane = memoryview(frame.planes[0])
            stride = frame.planes[0].line_size
            marker = b"".join(bytes([235 if index & (1 << bit) else 16]) * 24 for bit in range(8))
            for y in range(16):
                plane[y * stride:y * stride + len(marker)] = marker
            frame.pts = index
            after_copy = time.perf_counter()
            copies.append(after_copy - when)
            packets.extend(encoder.encode(frame))
            encodes.append(time.perf_counter() - after_copy)
        packets.extend(encoder.encode(None))
    finally:
        done.set()
        gpu_thread.join()
    elapsed, cpu = time.perf_counter() - start, time.process_time() - cpu_start
    access_units = folder / f"mf-{rate}.annexb"
    access_units.write_bytes(b"".join(bytes(packet) for packet in packets))
    with av.open(str(access_units), format="h264") as video:
        read = set()
        for frame in video.decode(video=0):
            assert (frame.width, frame.height) == (WIDTH, HEIGHT)
            y = memoryview(frame.planes[0])
            row = frame.planes[0].line_size * 8
            read.add(sum((1 << bit) for bit in range(8) if y[row + bit * 24 + 12] > 128))
    print(json.dumps({
        "target_mbps": rate, "width": WIDTH, "height": HEIGHT, "encoded": len(packets),
        "decoded_unique": len(read), "encoded_fps": round(len(packets) / elapsed, 2),
        "media_payload_mbps": round(access_units.stat().st_size * 8 * FPS / FRAMES / 1e6, 3),
        "process_cpu_cores": round(cpu / elapsed, 3), "cpu_plane_copy": summarize(copies),
        "cpu_bgra_nv12_sample": summarize(conversion), "mft_encode_call": summarize(encodes),
        "gpu_samples_percent": gpu,
        "sha256": hashlib.sha256(access_units.read_bytes()).hexdigest(),
    }), flush=True)
    if read != set(range(FRAMES)):
        raise RuntimeError("Decoded frame identifier mismatch")


if __name__ == "__main__":
    print(json.dumps({"hardware_mft": hardware_candidates()}), flush=True)
    output = Path(sys.argv[1])
    output.mkdir(parents=True, exist_ok=True)
    for bitrate in (21, 32):
        benchmark(bitrate, output)
