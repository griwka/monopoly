using System.Runtime.InteropServices;
namespace Alo.Client.Services;
internal sealed class MicFilter : IDisposable
{
    [DllImport("rnnoise",CallingConvention=CallingConvention.Cdecl)] private static extern nint rnnoise_create(nint model);
    [DllImport("rnnoise",CallingConvention=CallingConvention.Cdecl)] private static extern void rnnoise_destroy(nint state);
    [DllImport("rnnoise",CallingConvention=CallingConvention.Cdecl)] private static extern float rnnoise_process_frame(nint state,[Out]float[] output,[In]float[] input);
    private nint state=rnnoise_create(0);
    private readonly float[] input=new float[480],output=new float[480];
    public void Process(short[] samples){
        if(state==0)throw new InvalidOperationException("Не удалось запустить шумоподавление.");
        for(int p=0;p+480<=samples.Length;p+=480){
            for(int i=0;i<480;i++)input[i]=samples[p+i];
            rnnoise_process_frame(state,output,input);
            for(int i=0;i<480;i++)samples[p+i]=(short)Math.Clamp(output[i],short.MinValue,short.MaxValue);
        }
    }
    public void Dispose(){if(state!=0){rnnoise_destroy(state);state=0;}}
}
