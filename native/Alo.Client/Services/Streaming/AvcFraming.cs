using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
namespace Alo.Client.Services.Streaming;
// Proposed bounded framing adapter; no decoder, SPS dimension parser or codec implementation.
internal static class AvcFraming
{
    internal const int MaxAu=2*1024*1024;
    private static (int Offset,int Length) Start(ReadOnlySpan<byte> b,int offset)
    {
        for(int i=offset;i<=b.Length-3;i++)
        {
            if(b[i]!=0||b[i+1]!=0)continue;
            if(b[i+2]==1)return(i,3);
            if(i<=b.Length-4&&b[i+2]==0&&b[i+3]==1)return(i,4);
        }
        return(-1,0);
    }
    internal static List<byte[]> SplitAnnexB(byte[] au)
    {
        if(au.Length==0||au.Length>MaxAu)throw new InvalidDataException("Invalid AU size");
        var first=Start(au,0);
        if(first.Offset<0||au.AsSpan(0,first.Offset).ToArray().Any(v=>v!=0))throw new InvalidDataException("Missing start code");
        var result=new List<byte[]>(); var current=first;
        while(current.Offset>=0)
        {
            int from=current.Offset+current.Length; var next=Start(au,from);
            int end=next.Offset>=0?next.Offset:au.Length;
            while(end>from&&au[end-1]==0)end--;
            if(end<=from||result.Count>=256||(au[from]&0x80)!=0||(au[from]&31) is 0 or >=24)throw new InvalidDataException("Invalid NAL");
            result.Add(au.AsSpan(from,end-from).ToArray());current=next;
        }
        return result;
    }
    internal static bool IsIdr(IEnumerable<byte[]> nals)=>nals.Any(n=>n.Length>0&&(n[0]&31)==5);
    internal static byte[] ToAnnexB(IReadOnlyList<byte[]> nals)
    {
        var payload = ToLengthPrefixed(nals);
        int offset = 0;
        foreach (var nal in nals)
        {
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(offset, 4), 1);
            offset += nal.Length + 4;
        }
        return payload;
    }
    internal static byte[] ToLengthPrefixed(IReadOnlyList<byte[]> nals)
    {
        int size=0; foreach(var nal in nals){if(nal.Length==0)throw new InvalidDataException();size=checked(size+4+nal.Length);if(size>MaxAu)throw new InvalidDataException();}
        var result=new byte[size];int pos=0;
        foreach(var nal in nals){BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(pos,4),(uint)nal.Length);pos+=4;nal.CopyTo(result,pos);pos+=nal.Length;}
        return result;
    }
    // Minimal one-SPS/one-PPS AVCDecoderConfigurationRecord for baseline/main, 4-byte NAL lengths.
    // Reject High profiles here; implement spec's additional fields before enabling High.
    internal static byte[] BuildAvcC(byte[] sps,byte[] pps)
    {
        if(sps.Length<4||sps.Length>ushort.MaxValue||pps.Length<2||pps.Length>ushort.MaxValue||
            (sps[0]&31)!=7||(pps[0]&31)!=8||sps[1] is not (66 or 77))throw new InvalidDataException("Unsupported SPS/PPS");
        var data=new byte[11+sps.Length+pps.Length];data[0]=1;data[1]=sps[1];data[2]=sps[2];data[3]=sps[3];data[4]=0xff;data[5]=0xe1;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(6,2),(ushort)sps.Length);sps.CopyTo(data,8);
        int off=8+sps.Length;data[off++]=1;BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(off,2),(ushort)pps.Length);pps.CopyTo(data,off+2);return data;
    }
}
