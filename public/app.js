const by = id => document.getElementById(id);
const el = (tag, text) => Object.assign(document.createElement(tag), {textContent:text});
const notify = text => { by("notice").textContent = text; };
let token = localStorage.radioToken || "", user, sid, rid, voice, mic, screen, ice, channels = [];
let version = 0, polling = false, promptAction, lastChat, lastNav;
const invitation = new URLSearchParams(location.hash.slice(1));
let invited = invitation.get("join");
const desktop = location.hostname === "radio.invalid";
function parseInvite(input){
  if(!input.includes("#"))return {join:input.trim()};
  return Object.fromEntries(new URLSearchParams(input.split("#")[1]));
}
const peers = new Map();
async function api(action, data = {}) {
  const res = await fetch("/api/" + action, {method:"POST",headers:{"Content-Type":"application/json",Authorization:"Bearer "+token},body:JSON.stringify({sid,...data})});
  const reply = await res.json();
  if (!res.ok) throw Error(reply.error || "Ошибка сервера");
  return reply;
}
function run(fn) { return (...args) => Promise.resolve().then(()=>fn(...args)).catch(err=>notify(err.message)); }
function ask(title, action, kind=false, cancel=true) {
  by("inviteField").hidden=true;promptAction=action; by("promptTitle").textContent=title; by("kind").hidden=!kind;
  by("error").textContent=""; by("value").value=""; by("cancel").hidden=!cancel;
  by("dialog").showModal(); by("value").focus();
}
by("dialog").oncancel=e=>{if(by("cancel").hidden)e.preventDefault();};
by("cancel").onclick=()=>by("dialog").close();
by("entry").onsubmit=async e=>{
  e.preventDefault(); const submit=e.submitter; submit.disabled=true;
  try {const next=await promptAction(by("value").value.trim()); by("dialog").close(); if(next) await next();}
  catch(err){by("error").textContent=err.message;notify(err.message);}
  finally{submit.disabled=false;}
};
async function spaces(preferred) {
  const state=await api("spaces"); user=state.user;
  by("profile").textContent=user.name; by("servers").replaceChildren();
  for(const space of state.spaces) by("servers").add(new Option(space.name,space.id));
  await selectSpace(preferred || state.spaces[0]?.id);
}
async function selectSpace(id) {
  if(voice) await leave();
  version++; sid=id; rid=null; lastNav=lastChat=null; channels=[];
  by("channels").replaceChildren(); by("history").replaceChildren(); by("invite").hidden=!id;
  by("composer").hidden=true; by("add").hidden=true;
  if(id){by("servers").value=id; await refresh();}
  else {by("title").textContent="Своя компания";by("history").append(el("p","Создай свой сервер или введи код приглашения друга."));}
}
by("servers").onchange=run(e=>selectSpace(Number(e.target.value)));
by("create").onclick=()=>ask("Название сервера",async name=>{const s=await api("create",{name});return ()=>spaces(s.id);});
by("join").onclick=()=>ask("Код приглашения",async invite=>{const s=await api("join",{invite:parseInvite(invite).join});return ()=>spaces(s.id);});
by("invite").onclick=run(async()=>{const {invite}=await api("invite");const url=new URL("/",location.origin);url.hash=new URLSearchParams({join:invite});const value=desktop ? invite : url.href;try{await navigator.clipboard.writeText(value);notify(desktop ? "Код приглашения скопирован." : "Ссылка приглашения скопирована.");}catch{notify(value);}});
by("add").onclick=()=>ask("Название канала",async name=>{await api("room",{name,kind:by("kind").value});return refresh;},true);
by("composer").onsubmit=e=>{e.preventDefault();run(async()=>{
  const text=by("message").value;if(!text.trim())return;
  await api("send",{rid,text});if(by("message").value===text)by("message").value=""; await refresh();
})();};
function draw(state) {
  channels=state.rooms;
  const current=channels.find(r=>r.id===rid);
  by("composer").hidden=!current; by("add").hidden=user.id!==state.owner;
  by("title").textContent=current ? "# "+current.name : "Каналы";
  const navKey=JSON.stringify([channels,state.people,rid,voice]);
  if(navKey!==lastNav){
    lastNav=navKey; const nav=by("channels");nav.replaceChildren();
    for(const [kind,title] of [["text","Текстовые каналы"],["voice","Голосовые каналы"]]){
      nav.append(el("h3",title));
      for(const c of channels.filter(r=>r.kind===kind)){
        const b=el("button",(kind==="text"?"# ":"◖ ")+c.name);nav.append(b);
        if(c.id===rid || c.id===voice)b.className="active";
        b.onclick=run(async()=>{if(kind==="voice")await connect(c);else{rid=c.id;version++;await refresh();}});
        if(kind==="voice") for(const p of state.people.filter(p=>p.rid===c.id))nav.append(el("small","● "+p.name+" "));
      }
    }
  }
  const chatKey=JSON.stringify([rid,state.messages]);
  if(chatKey!==lastChat){
    const h=by("history"),atBottom=lastChat===null || h.scrollHeight-h.scrollTop-h.clientHeight<80;
    h.replaceChildren();lastChat=chatKey;
    for(const m of state.messages){
      const a=el("article","");a.append(el("b",m.name),el("time",new Date(m.stamp*1000).toLocaleTimeString("ru",{hour:"2-digit",minute:"2-digit"})),el("p",m.body));h.append(a);
    }
    if(!state.messages.length)h.append(el("p","В этом канале пока нет сообщений."));
    if(atBottom)h.scrollTop=h.scrollHeight;
  }
}
async function refresh(){
  if(!sid || polling)return;
  polling=true;
  try{
    const at=version;const state=await api("state",{rid});
    if(at!==version)return;
    if(!rid)rid=state.rooms.find(c=>c.kind==="text")?.id;
    draw(state);
    if(voice)await synchronize(state);
  }finally{polling=false;}
}
function dispose(id){
  const p=peers.get(id);if(!p)return;
  p.pc.close();for(const node of p.nodes)node.remove();peers.delete(id);
}
async function leave(){
  const old=sid;voice=null;version++;
  for(const id of peers.keys())dispose(id);
  for(const stream of [screen,mic])stream?.getTracks().forEach(t=>t.stop());
  screen=mic=null;by("controls").hidden=true;
  await api("voice",{sid:old,rid:null});
}
async function connect(c){
  if(voice===c.id)return;
  if(!navigator.mediaDevices)throw Error("Для звонка открой приложение через HTTPS или localhost.");
  if(voice)await leave();
  const stream=await navigator.mediaDevices.getUserMedia({audio:{echoCancellation:true,noiseSuppression:true},video:false});
  try{ice=(await api("voice",{rid:c.id})).iceServers;}catch(e){stream.getTracks().forEach(t=>t.stop());throw e;}
  mic=stream;voice=c.id;version++;notify("");by("controls").hidden=false;by("callName").textContent=c.name;
  by("mute").textContent="Выключить микрофон";by("share").textContent="Показать экран";
  await refresh();
}
function tracks(){return [mic?.getAudioTracks()[0],screen?.getVideoTracks()[0],screen?.getAudioTracks()[0]];}
async function replace(){
  for(const p of peers.values())await Promise.all(p.slots.map((s,i)=>s.sender.replaceTrack(tracks()[i]||null)));
}
by("leave").onclick=run(leave);
by("mute").onclick=()=>{const t=mic.getAudioTracks()[0];t.enabled=!t.enabled;by("mute").textContent=t.enabled?"Выключить микрофон":"Включить микрофон";};
async function stopShare(){screen?.getTracks().forEach(t=>t.stop());screen=null;await replace();by("share").textContent="Показать экран";}
by("share").onclick=run(async()=>{
  if(screen){await stopShare();return;}
  const stream=await navigator.mediaDevices.getDisplayMedia({video:{width:{ideal:1280,max:1280},height:{ideal:720,max:720},frameRate:{ideal:20,max:25}},audio:true,systemAudio:"include",selfBrowserSurface:"exclude"});
  if(!voice){stream.getTracks().forEach(t=>t.stop());return;}
  screen=stream;screen.getVideoTracks()[0].onended=run(stopShare);await replace();
  by("share").textContent="Остановить показ";
  notify(screen.getAudioTracks().length?"":"Экран передаётся без звука. Для звука игры выбери весь экран и включи системный звук.");
});
async function makePeer(other,self){
  const pc=new RTCPeerConnection({iceServers:ice});
  const p={pc,slots:[],nodes:[],pending:[],session:other.session};
  peers.set(other.id,p);
  const signal=payload=>api("signal",{peer:other.id,source:self.session,target:other.session,payload});
  p.signal=signal;
  pc.onicecandidate=e=>{if(e.candidate)run(()=>signal({candidate:e.candidate}))();};
  pc.onconnectionstatechange=()=>{if(pc.connectionState==="failed")notify("Прямое соединение не удалось. Проверьте доступность TURN и переподключитесь к каналу.");};
  pc.ontrack=e=>{
    const t=e.track,node=document.createElement(t.kind==="video"?"video":"audio");
    node.autoplay=true;node.playsInline=true;node.controls=t.kind==="video";node.title=other.name;
    node.srcObject=new MediaStream([t]);p.nodes.push(node);by("media").append(node);
    if(t.kind==="video"){
      node.hidden=t.muted;
      t.onmute=()=>node.hidden=true;t.onunmute=()=>node.hidden=false;
    }
    node.play().catch(()=>{node.controls=true;});
  };
  if(user.id<other.id){
    p.slots=["audio","video","audio"].map(kind=>pc.addTransceiver(kind,{direction:"sendrecv"}));
    await replace();
    await pc.setLocalDescription(await pc.createOffer());await signal({description:pc.localDescription});
  }
}
async function synchronize(state){
  const self=state.people.find(p=>p.id===user.id && p.rid===voice);
  if(!self){await leave();notify("Связь прервалась. Подключись к каналу снова.");return;}
  const others=state.people.filter(p=>p.rid===voice && p.id!==user.id);
  for(const [id,p] of peers)if(!others.some(o=>o.id===id && o.session===p.session))dispose(id);
  for(const o of others)if(!peers.has(o.id))await makePeer(o,self);
  for(const s of state.signals){
    const p=peers.get(s.peer);if(!p || p.session!==s.source)continue;
    const {candidate,description}=s.payload;
    if(description){
      await p.pc.setRemoteDescription(description);
      if(description.type==="offer"){
        p.slots=p.pc.getTransceivers();p.slots.forEach(t=>t.direction="sendrecv");await replace();
        await p.pc.setLocalDescription(await p.pc.createAnswer());await p.signal({description:p.pc.localDescription});
      }
      for(const c of p.pending)await p.pc.addIceCandidate(c);p.pending=[];
    } else if(candidate){if(p.pc.remoteDescription)await p.pc.addIceCandidate(candidate);else p.pending.push(candidate);}
  }
}
async function enter(){
  const selected=invited ? (await api("join",{invite:invited})).id : undefined;
  history.replaceState(null,"",location.pathname);
  await spaces(selected);
}
async function start(){
  if(token){try{await enter();return;}catch(e){if(e.message!=="Войдите заново")throw e;}}
  ask("Как тебя называть?",async name=>{
    const entered=parseInvite(by("inviteInput").value);
    const invite=invitation.get("join") || invitation.get("access") || entered.access || entered.join;
    token=(await api("register",{name,invite})).token;
    localStorage.radioToken=token;invited=invitation.get("join") || entered.join;
    return enter;
  },false,false);
  by("inviteField").hidden=Boolean(invited || invitation.get("access"));
}
run(start)();setInterval(run(refresh),1100);
