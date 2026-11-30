const by=id=>document.getElementById(id);
const defaults={inputDevice:"",outputDevice:"",noise:true,echo:true,gain:true,volume:85};
let stored;
try {stored=JSON.parse(localStorage.radioSound||"{}");}catch{stored={};}
export const settings={...defaults,...stored};
const save=()=>localStorage.radioSound=JSON.stringify(settings);

export async function openMic(){
  const audio={echoCancellation:settings.echo,noiseSuppression:settings.noise,autoGainControl:settings.gain};
  if(settings.inputDevice)audio.deviceId={exact:settings.inputDevice};
  return navigator.mediaDevices.getUserMedia({audio});
}
export function meter(stream){
  const ctx=new AudioContext(), source=ctx.createMediaStreamSource(stream), analyser=ctx.createAnalyser();
  analyser.fftSize=512;source.connect(analyser);ctx.resume().catch(()=>{});
  const samples=new Float32Array(analyser.fftSize);
  return {
    level(){analyser.getFloatTimeDomainData(samples);let sum=0;for(const x of samples)sum+=x*x;return Math.min(1,Math.sqrt(sum/samples.length)*5);},
    close(){source.disconnect();analyser.disconnect();ctx.close().catch(()=>{});}
  };
}
export async function applyOutput(node,silent){
  node.muted=silent;node.volume=settings.volume/100;
  if(node.setSinkId && node.sinkId!==settings.outputDevice)await node.setSinkId(settings.outputDevice);
}
export function setupSound({getMic,changeMic,updateOutput}){
  const dialog=by("soundDialog"), status=by("soundMessage");
  let testing=false,stream,ownStream,monitor,timer,epoch=0;
  async function list(){
    const devices=await navigator.mediaDevices.enumerateDevices();
    for(const [id,kind] of [["inputDevice","audioinput"],["outputDevice","audiooutput"]]){
      const select=by(id);select.replaceChildren(new Option("По умолчанию в Windows",""));
      const matching=devices.filter(d=>d.kind===kind && d.deviceId && d.deviceId!=="default");
      for(const [i,d] of matching.entries())select.add(new Option(d.label || "Устройство "+(i+1),d.deviceId));
      if(settings[id] && !matching.some(d=>d.deviceId===settings[id]))select.add(new Option("Сохранённое устройство недоступно",settings[id]));
      select.value=settings[id];
    }
    by("outputDevice").disabled=!HTMLMediaElement.prototype.setSinkId;
  }
  function stop(){
    epoch++;testing=false;clearInterval(timer);monitor?.close();monitor=null;
    if(ownStream)stream?.getTracks().forEach(t=>t.stop());
    stream=null;ownStream=false;by("level").value=0;by("micTest").textContent="Проверить микрофон";
  }
  async function test(){
    stop();const gen=epoch;const existing=getMic();const next=existing || await openMic();
    if(gen!==epoch || !dialog.open){if(!existing)next.getTracks().forEach(t=>t.stop());return;}
    stream=next;ownStream=!existing;monitor=meter(stream);testing=true;
    timer=setInterval(()=>by("level").value=monitor.level(),80);
    by("micTest").textContent="Завершить проверку";await list();
  }
  const safe=fn=>async()=>{try{status.textContent="";await fn();}catch(e){status.textContent=e.message;}};
  by("soundSettings").onclick=safe(async()=>{
    dialog.showModal();for(const key of ["noise","echo","gain"])by(key).checked=settings[key];
    by("volume").value=settings.volume;await list();
    if(!getMic())status.textContent="Проверка микрофона откроет список доступных устройств.";
  });
  by("testOutput").onclick=safe(async()=>{
    const ctx=new AudioContext(), out=ctx.createMediaStreamDestination(), osc=ctx.createOscillator(), gain=ctx.createGain();
    const audio=new Audio();
    try{
      await ctx.resume();await applyOutput(audio,false);
      osc.connect(gain);gain.connect(out);audio.srcObject=out.stream;
      const start=ctx.currentTime;osc.frequency.value=560;
      gain.gain.setValueAtTime(.001,start);gain.gain.exponentialRampToValueAtTime(.13,start+.05);
      gain.gain.exponentialRampToValueAtTime(.001,start+.55);
      const finished=new Promise(resolve=>osc.onended=resolve);
      osc.start();osc.stop(start+.6);await audio.play();await finished;
    }finally{audio.pause();audio.srcObject=null;out.stream.getTracks().forEach(t=>t.stop());await ctx.close();}
  });
  by("micTest").onclick=safe(()=>testing?stop():test());
  by("closeSound").onclick=()=>dialog.close();dialog.onclose=stop;
  navigator.mediaDevices?.addEventListener("devicechange",safe(async()=>{if(dialog.open)await list();}));
  for(const key of Object.keys(defaults)){
    const field=by(key);
    field.onchange=safe(async()=>{
      const previous=settings[key], again=testing;
      settings[key]=field.type==="checkbox"?field.checked:key==="volume"?Number(field.value):field.value;
      const output=key==="volume" || key==="outputDevice";
      try{
        if(output)await updateOutput();
        else {stop();if(getMic())await changeMic();if(again)await test();}
        save();
      }catch(e){
        settings[key]=previous;if(field.type==="checkbox")field.checked=previous;else field.value=previous;
        if(output)await updateOutput();throw e;
      }
    });
  }
}
