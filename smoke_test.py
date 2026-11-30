import os, subprocess, tempfile, time, urllib.request
from pathlib import Path
from playwright.sync_api import sync_playwright

def name(page, value):
    page.goto(url)
    page.locator("#value").fill(value)
    page.get_by_text("Продолжить",exact=True).click()
    page.locator("#profile").get_by_text(value).wait_for()

def submit(page, button, value):
    page.get_by_role("button",name=button,exact=True).click()
    page.locator("#value").fill(value)
    page.get_by_text("Продолжить",exact=True).click()
    page.locator("#dialog").wait_for(state="hidden")

url="http://127.0.0.1:18765"
with tempfile.TemporaryDirectory() as d, sync_playwright() as pw:
    server=subprocess.Popen(["python","server.py"],env={**os.environ,"SQUAD_DB":str(Path(d)/"test.db"),"SQUAD_PORT":"18765","SQUAD_ICE":"[]"},stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        for _ in range(30):
            try: urllib.request.urlopen(url).close();break
            except OSError: time.sleep(.1)
        browser=pw.chromium.launch(channel="msedge",headless=True,args=["--use-fake-ui-for-media-stream","--use-fake-device-for-media-stream","--autoplay-policy=no-user-gesture-required"])
        a,b=[browser.new_page() for _ in range(2)]
        for page in (a,b):
            page.add_init_script("""window.pcs=[];window.RTCPeerConnection=class extends RTCPeerConnection {constructor(...a){super(...a);pcs.push(this)}}""")
        name(a,"Лена");name(b,"Иван");submit(a,"Создать","Друзья")
        a.locator("#invite").wait_for()
        code=a.evaluate("""async()=> (await (await fetch('/api/invite',{method:'POST',headers:{Authorization:'Bearer '+localStorage.radioToken},body:JSON.stringify({sid:+document.querySelector('.serverButton[aria-current=true]').dataset.id})})).json()).invite""")
        submit(b,"По коду",code)
        a.locator("#message").fill("Проверка связи");a.locator("#composer button").click()
        b.locator("#history").get_by_text("Проверка связи").wait_for()
        for page in (a,b):page.get_by_role("button",name="◖ Игровая").click()
        for page in (a,b):page.wait_for_function("pcs.some(p=>p.connectionState==='connected')",timeout=20000)
        a.get_by_text("Выключить микрофон",exact=True).click()
        b.locator("#callPeople").get_by_text("Микрофон выкл.",exact=True).wait_for()
        a.locator("#deafen").click()
        assert a.locator("#media audio").evaluate_all("nodes => nodes.every(n=>n.muted)")
        a.locator("#deafen").click()
        a.locator("#soundSettings").click()
        a.locator("#noise").uncheck()
        a.wait_for_function("localStorage.radioSound && JSON.parse(localStorage.radioSound).noise===false")
        a.locator("#micTest").click()
        a.get_by_text("Завершить проверку",exact=True).wait_for()
        a.locator("#closeSound").click()
        a.get_by_text("Включить микрофон",exact=True).click()
        # Use synthetic video and audio to verify transport independently of the OS picker.
        a.evaluate("""() => {navigator.mediaDevices.getDisplayMedia=async()=>{const c=document.createElement('canvas');c.width=2560;c.height=1440;const ctx=c.getContext('2d');let x=0;setInterval(()=>{ctx.clearRect(x,0,100,100);x=(x+13)%2400;ctx.fillRect(x,0,100,100);},16);const s=c.captureStream(60);const ac=new AudioContext();const osc=ac.createOscillator(),dst=ac.createMediaStreamDestination();osc.connect(dst);osc.start();await ac.resume();s.addTrack(dst.stream.getAudioTracks()[0]);return s;}}""")
        a.locator("#quality").select_option("qhd")
        a.locator("#share").click()
        a.locator("#casting").wait_for()
        a.locator("#quality").select_option("smooth")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxBitrate===6000000")
        a.locator("#quality").select_option("qhd")
        a.wait_for_function("""()=>{const s=pcs[0].getSenders().find(s=>s.track?.kind==='video');const e=s.getParameters().encodings[0];return e.maxBitrate===16000000 && e.maxFramerate===60;}""")
        b.wait_for_function("document.querySelector('#media video')?.videoWidth>0",timeout=30000)
        measured=b.locator("#media video").evaluate("""async video=>{
          const frames=video.getVideoPlaybackQuality().totalVideoFrames,start=performance.now();
          await new Promise(resolve=>setTimeout(resolve,3000));
          return {width:video.videoWidth,height:video.videoHeight,fps:Math.round(1000*(video.getVideoPlaybackQuality().totalVideoFrames-frames)/(performance.now()-start))};
        }""")
        print("QHD playback sample:",measured)
        a.locator("#quality").select_option("low")
        a.wait_for_function("pcs[0].getSenders().find(s=>s.track?.kind==='video').getParameters().encodings[0].maxFramerate===20")
        b.locator("#callPeople").get_by_text("Показывает экран",exact=False).wait_for()
        b.wait_for_function("""async()=>{const pc=pcs[0],r=await pc.getStats();const rx=[...r.values()].filter(s=>s.type==='inbound-rtp' && s.bytesReceived>0);return rx.some(s=>s.kind==='video' && s.framesDecoded>0) && rx.filter(s=>s.kind==='audio').length===2;}""",timeout=20000)
        a.locator("#share").click();a.locator("#leave").click()
        b.wait_for_function("pcs[0].connectionState==='closed'")
        b.reload();b.locator("#history").get_by_text("Проверка связи").wait_for()
        print("Two Edge clients: chat, invitation, WebRTC voice, synthetic screen video and audio, mute, leave, reload OK")
        browser.close()
    finally: server.terminate();server.wait()


