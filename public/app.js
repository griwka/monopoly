import {art,cue,messageBody,setupKit,setupFriends,aloFileType,decorate} from "./kit.js";
import {closeStream,openMic, meter, applyOutput, setupSound, messageFor} from "./sound.js";
const by = id => document.getElementById(id);
const el = (tag, text) => Object.assign(document.createElement(tag), {textContent:text});
let noticeTimer;
const notify = text => {
  clearTimeout(noticeTimer);by("notice").textContent=text;
  if(text)noticeTimer=setTimeout(()=>by("notice").textContent="",12000);
};
let token = localStorage.radioToken || "", user, sid, rid, voice, mic, screen, ice, channels = [];
let version = 0, polling = false, promptAction, lastChat, lastNav;
const invitation = new URLSearchParams(location.hash.slice(1));
let invited = invitation.get("join");
const desktop = location.hostname === "radio.invalid";
const host=desktop && window.chrome?.webview;
const pendingSaves=new Map();
if(host)host.addEventListener("message",({data})=>{
  if(typeof data!=="string")return;
  if(data.startsWith("notice:"))notify(data.slice(7));
  if(data.startsWith("ready:"))pendingSaves.get(data.slice(6))?.();
});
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
function run(fn) { return (...args) => Promise.resolve().then(()=>fn(...args)).catch(err=>notify(messageFor(err))); }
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
  catch(err){by("error").textContent=messageFor(err);}
  finally{submit.disabled=false;}
};
async function spaces(preferred) {
  const state=await api("spaces"); user=state.user;updateTray();
  for(const key of ["avatar","frame"])if(user[key]!==undefined)by(key).value=user[key];
  decorate(by("myAvatar"),by("avatar").value,by("frame").value);
  by("profile").textContent=user.name;
  by("myAvatar").textContent=initials(user.name);
  by("serverList").replaceChildren();
  for(const space of state.spaces){
    const button=el("button",initials(space.name));
    button.className="serverButton";
    button.title=space.name;
    button.setAttribute("aria-label",space.name);
    button.dataset.id=space.id;
    button.onclick=run(()=>space.id===sid ? undefined : selectSpace(space.id));
    by("serverList").append(button);
  }
  await selectSpace(preferred || state.spaces[0]?.id);
}
async function selectSpace(id) {
  if(voice) await leave();
  version++; sid=id; rid=null; lastNav=lastChat=null; channels=[];
  by("channels").replaceChildren(); by("history").replaceChildren(); by("invite").hidden=!id;
  by("composer").hidden=true; by("manage").hidden=by("add").hidden=true;
  by("searchButton").hidden=!id;let name="Alo";
  for(const button of by("serverList").children){
    const selected=Number(button.dataset.id)===id;
    button.setAttribute("aria-current",String(selected));
    if(selected)name=button.title;
  }
  by("spaceName").textContent=name;
  by("brandName").hidden=!id;
  if(id) await refresh();
  else {
    by("title").textContent="Главная";
    const welcome=emptyState("Собери своих","Создай сервер для своей команды или введи приглашение друга.","");
    const actions=el("div","");actions.className="row";
    for(const [id,label] of [["create","Создать сервер"],["join","Ввести код"]]){
      const button=el("button",label);button.onclick=()=>by(id).click();
      if(id==="create")button.className="primary";
      actions.append(button);
    }
    welcome.append(actions);by("history").append(welcome);
  }
}
function initials(name){
  const parts=name.trim().split(/\s+/);
  return (Array.from(parts[0])[0]+(parts.length>1 ? Array.from(parts[parts.length-1])[0] : "")).toLocaleUpperCase("ru");
}
function emptyState(title,description,mark){
  const block=el("div","");block.className="empty";
  const icon=art("empty-states",mark?"empty-chat":"welcome");icon.className="emptyIllustration";
  block.append(icon,el("h2",title),el("p",description));
  return block;
}
function toggleChannels(open){
  document.body.classList.toggle("showNav",open);
  by("menu").setAttribute("aria-expanded",String(open));
}
by("menu").onclick=()=>toggleChannels(!document.body.classList.contains("showNav"));
document.querySelector("main").addEventListener("click",e=>{if(!by("menu").contains(e.target))toggleChannels(false);});
by("create").onclick=()=>ask("Название сервера",async name=>{const s=await api("create",{name});return ()=>spaces(s.id);});
by("join").onclick=()=>ask("Код приглашения",async invite=>{const s=await api("join",{invite:parseInvite(invite).join});return ()=>spaces(s.id);});
by("invite").onclick=run(async()=>{const {invite}=await api("invite");const url=new URL("/",location.origin);url.hash=new URLSearchParams({join:invite});const value=desktop ? invite : url.href;try{await navigator.clipboard.writeText(value);notify(desktop ? "Код приглашения скопирован." : "Ссылка приглашения скопирована.");}catch{notify(value);}});
by("add").onclick=()=>ask("Название канала",async name=>{await api("room",{name,kind:by("kind").value});return refresh;},true);
by("manage").onclick=()=>{
  by("rotate").hidden=false;by("confirmRotate").hidden=true;
  by("serverName").value=by("spaceName").textContent;by("editRoom").replaceChildren(...channels.map(c=>new Option(c.name,c.id)));
  by("editRoom").onchange();by("managed").textContent="";by("manageDialog").showModal();
};
by("editRoom").onchange=()=>by("roomName").value=by("editRoom").selectedOptions[0]?.text||"";
by("closeManage").onclick=()=>by("manageDialog").close();
function manage(fn){return async e=>{e.preventDefault();try{await fn();}catch(err){by("managed").textContent=messageFor(err);}};}
by("management").onsubmit=manage(async()=>{
  const name=by("serverName").value.trim();await api("rename_space",{name});
  by("spaceName").textContent=name;const b=by("serverList").querySelector('[aria-current=true]');
  b.title=name;b.setAttribute("aria-label",name);b.textContent=initials(name);by("managed").textContent="Название сохранено.";
});
by("saveRoom").onclick=manage(async()=>{
  const name=by("roomName").value.trim();await api("rename_room",{rid:Number(by("editRoom").value),name});
  by("editRoom").selectedOptions[0].text=name;await refresh();by("managed").textContent="Канал переименован.";
});
by("rotate").onclick=()=>{by("rotate").hidden=true;by("confirmRotate").hidden=false;by("cancelRotate").focus();};
by("cancelRotate").onclick=()=>{by("confirmRotate").hidden=true;by("rotate").hidden=false;by("rotate").focus();};
by("acceptRotate").onclick=manage(async()=>{
  by("acceptRotate").disabled=true;
  try{await api("rotate_invite");by("cancelRotate").click();by("managed").textContent="Новый код доступен через «Пригласить друзей».";}
  finally{by("acceptRotate").disabled=false;}
});
by("file").onchange=run(async()=>{
  const file=by("file").files[0],target={sid,rid};by("file").value="";if(!file)return;
  if(!file.size || file.size>8*1024*1024)throw Error("Выберите файл от 1 байта до 8 МиБ.");
  const content=await new Promise((ok,fail)=>{const reader=new FileReader();reader.onload=()=>ok(reader.result.split(",")[1]);reader.onerror=()=>fail(reader.error);reader.readAsDataURL(file);});
  notify("Отправляем файл…");await api("upload",{...target,name:file.name,content});notify("");await refresh();
});
function attachment(m){
  const box=el("div",""),target={sid,rid,mid:m.id};
  const imageType=({"png":"png","jpg":"jpeg","jpeg":"jpeg","webp":"webp","gif":"gif"})[m.filename.toLowerCase().split(".").pop()];
  const button=el("button",(imageType?"Открыть фото":"Скачать")+" · "+m.filename+" · "+Math.ceil(m.bytes/1024)+" КиБ");
  button.prepend(art("file-types",aloFileType(m.filename)));
  button.onclick=run(async()=>{
    const result=await api("download",target);
    const bytes=Uint8Array.from(atob(result.content),c=>c.charCodeAt(0));
    const blob=new Blob([bytes],{type:imageType?"image/"+imageType:"application/octet-stream"});
    function save(){
      const url=URL.createObjectURL(blob),link=el("a","");
      link.href=url;link.download=m.filename;
      if(host){
        pendingSaves.set(url,()=>{pendingSaves.delete(url);link.click();});
        host.postMessage("save\n"+url+"\n"+m.filename);
      }else link.click();
      setTimeout(()=>{
        if(pendingSaves.delete(url))notify("Не удалось начать загрузку. Нажми «Сохранить» ещё раз.");
        URL.revokeObjectURL(url);
      },30000);
    }
    if(imageType){
      const img=el("img","");img.alt=m.filename;img.className="chatPhoto";
      img.src="data:image/"+imageType+";base64,"+result.content;
      const download=el("button","Сохранить "+m.filename);download.onclick=save;box.replaceChildren(img,download);
    }else save();
  });box.append(button);return box;
}
by("composer").onsubmit=e=>{e.preventDefault();run(async()=>{
  const text=by("message").value;if(!text.trim())return;
  await api("send",{rid,text});if(by("message").value===text)by("message").value=""; await refresh();
})();};
function draw(state) {
  channels=state.rooms;
  if(state.spaceName && by("spaceName").textContent!==state.spaceName){
    by("spaceName").textContent=state.spaceName;
    const selected=by("serverList").querySelector('[aria-current=true]');
    if(selected){selected.title=state.spaceName;selected.setAttribute("aria-label",state.spaceName);selected.textContent=initials(state.spaceName);}
  }
  const current=channels.find(r=>r.id===rid);
  by("composer").hidden=!current; by("manage").hidden=by("add").hidden=user.id!==state.owner;
  by("title").textContent=current ? current.name : "Каналы";
  if(current)by("message").placeholder="Написать в #"+current.name;
  const navKey=JSON.stringify([channels,state.people,rid,voice]);
  if(navKey!==lastNav){
    lastNav=navKey; const nav=by("channels");nav.replaceChildren();
    for(const [kind,title] of [["text","Текстовые каналы"],["voice","Голосовые каналы"]]){
      nav.append(el("h3",title));
      for(const c of channels.filter(r=>r.kind===kind)){
        const b=el("button",(kind==="text"?"# ":"◖ ")+c.name);nav.append(b);
        if(c.id===rid || c.id===voice)b.className="active";
        b.onclick=run(async()=>{toggleChannels(false);if(kind==="voice")await connect(c);else{rid=c.id;version++;await refresh();}});
        if(kind==="voice") for(const p of state.people.filter(p=>p.rid===c.id))nav.append(el("small","● "+p.name+" "));
      }
    }
  }
  const chatKey=JSON.stringify([rid,state.messages]);
  if(chatKey!==lastChat){
    const h=by("history"),atBottom=lastChat===null || h.scrollHeight-h.scrollTop-h.clientHeight<80;
    const sameRoom=h.dataset.room===String(rid);
    if(!sameRoom)h.replaceChildren();
    const existing=new Map([...h.querySelectorAll("article")].map(node=>[Number(node.dataset.mid),node]));
    const lastId=existing.size?Math.max(...existing.keys()):0;
    const roomWasOpen=sameRoom && lastChat!==null;
    h.querySelector(".empty")?.remove();h.dataset.room=rid;lastChat=chatKey;
    for(const m of state.messages){
      const prior=existing.get(m.id);
      if(prior){decorate(prior.querySelector('.avatar'),m.avatar,m.frame);existing.delete(m.id);continue;}
      const a=el("article","");
      a.dataset.mid=m.id;
      if(roomWasOpen && m.id>lastId){a.className="arrived";if(m===state.messages.at(-1))cue(m.name===user.name?"message-out":"message-in");}
      const avatar=el("span",initials(m.name));avatar.className="avatar";decorate(avatar,m.avatar,m.frame);
      avatar.setAttribute("aria-hidden","true");
      const body=el("div","");
      const sent=new Date(m.stamp*1000);
      const time=el("time",sent.toLocaleTimeString("ru",{hour:"2-digit",minute:"2-digit"}));
      time.dateTime=sent.toISOString();time.title=sent.toLocaleString("ru");
      body.append(el("b",m.name),time,m.filename?attachment(m):messageBody(m.body));
      a.append(avatar,body);h.append(a);
    }
    for(const obsolete of existing.values())obsolete.remove();
    if(!state.messages.length && current)h.append(emptyState("# "+current.name,"Здесь пока тихо. Напиши первое сообщение.","#"));
    if(atBottom)h.scrollTop=h.scrollHeight;
  }
}
async function refresh(){
  if(!sid || polling)return;
  polling=true;
  try{
    const at=version;const state=await api("state",{rid});updateTray();
    if(at!==version)return;
    if(!rid)rid=state.rooms.find(c=>c.kind==="text")?.id;
    draw(state);
    if(voice){showPeople(state.people);await synchronize(state);}
  }finally{polling=false;}
}
let broadcastId=null;
let deaf=false,localMeter=null;
const callCards=new Map();
function localStatus(){return {muted:!mic?.getAudioTracks()[0]?.enabled,deaf,sharing:Boolean(screen),broadcastId};}
let trayState="";
function updateTray(available=navigator.onLine){
  const value=!available || !user?"offline":screen?"streaming":voice?(localStatus().muted?"muted":"in-call"):"online";
  if(host && value!==trayState){host.postMessage("tray:"+value);trayState=value;}
}
window.addEventListener("offline",()=>updateTray(false));window.addEventListener("online",()=>updateTray());
function publishStatus(){
  updateTray();
  const state=localStatus();
  by("mute").setAttribute("aria-pressed",state.muted);
  by("deafen").setAttribute("aria-pressed",deaf);
  by("deafen").textContent=deaf?"Включить звук":"Выключить звук";
  by("share").setAttribute("aria-pressed",state.sharing);
  for(const p of peers.values())if(p.channel?.readyState==="open")p.channel.send(JSON.stringify(state));
}
function statusChannel(p,channel){
  p.channel=channel;channel.onopen=publishStatus;
  channel.onclose=run(async()=>{
    p.watching=p.subscribed=false;displayPlayer(p);await syncTracks(p);
  });
  channel.onmessage=run(async e=>{
    let msg;try{msg=JSON.parse(e.data);}catch{return;}
    if(msg.type==="watch"){
      if(!screen || !broadcastId || msg.broadcastId!==broadcastId)return;
      p.subscribed=msg.on===true;
      await syncTracks(p);return;
    }
    const before=p.flags?.broadcastId;
    p.flags={muted:msg.muted===true,deaf:msg.deaf===true,sharing:msg.sharing===true,broadcastId:msg.broadcastId};
    if(!p.flags.sharing || before!==p.flags.broadcastId){p.watching=false;displayPlayer(p);}
  });
}
function collapsePlayer(player){
  if(!player)return;
  if(document.fullscreenElement===player)document.exitFullscreen().catch(()=>{});
  if(player.classList.contains("theater")){
    player.classList.remove("theater");if(host)host.postMessage("stream:restore");
  }
  player.querySelector(".expand").textContent="Во весь экран";
}
document.addEventListener("keydown",event=>{
  if(event.key==="Escape")collapsePlayer(document.querySelector(".streamPlayer.theater"));
});
function displayPlayer(p){
  if(!p.watching && document.pictureInPictureElement && p.player?.contains(document.pictureInPictureElement))document.exitPictureInPicture().catch(()=>{});
  if(p.player){if(!p.watching)collapsePlayer(p.player);p.player.hidden=!p.watching;}
  if(p.gameAudio)p.gameAudio.muted=!p.watching || deaf || p.gameMuted;
}
function toggleWatch(p,on){
  if(!p.flags?.sharing || p.channel?.readyState!=="open")return;
  p.watching=on;displayPlayer(p);
  p.channel.send(JSON.stringify({...localStatus(),type:"watch",broadcastId:p.flags.broadcastId,on}));

}
async function showCallCode(id,name){
  const peer=peers.get(id);
  if(!peer || peer.pc.connectionState!=="connected")throw Error("Дождись подключения собеседника.");
  const stats=await peer.pc.getStats();
  const transport=[...stats.values()].find(s=>s.type==="transport" && s.dtlsState==="connected");
  const pair=[transport?.localCertificateId,transport?.remoteCertificateId].map(key=>{
    const cert=stats.get(key);
    if(cert?.fingerprintAlgorithm?.toLowerCase()!=="sha-256" || !/^(?:[0-9a-f]{2}:){31}[0-9a-f]{2}$/i.test(cert.fingerprint))
      throw Error("Сертификаты этого соединения пока недоступны.");
    return cert.fingerprint.toUpperCase();
  });
  const digest=await crypto.subtle.digest("SHA-256",new TextEncoder().encode(pair.sort().join("|")));
  if(peers.get(id)!==peer || peer.pc.connectionState!=="connected")return;
  by("codeTitle").textContent="Проверка связи с "+name;
  by("callCode").textContent=Array.from(new Uint8Array(digest),n=>n.toString(16).padStart(2,"0")).join("").toUpperCase().match(/.{8}/g).join(" ");
  by("verifyDialog").dataset.peer=id;
  by("verifyDialog").showModal();
}
by("closeVerify").onclick=()=>by("verifyDialog").close();
function showPeople(people){
  const members=people.filter(p=>p.rid===voice);
  by("callSize").textContent=String(members.length);
  for(const [id,card] of callCards)if(!members.some(p=>p.id===id)){card.remove();callCards.delete(id);}
  for(const p of members){
    if(callCards.has(p.id)){decorate(callCards.get(p.id).querySelector("i"),p.avatar,p.frame);continue;}
    const card=el("span","");card.className="person";
    const info=el("span",p.name+(p.id===user.id?" · вы":""));info.append(el("small",""));
    const portrait=el("i",initials(p.name));decorate(portrait,p.avatar,p.frame);card.append(portrait,info);
    if(p.id!==user.id){
      const label=el("label","Громкость "),slider=el("input",""),value=el("output","");
      slider.type="range";slider.min=0;slider.max=100;slider.value=localStorage.getItem("radioMix."+p.id)??100;
      value.textContent=slider.value+"%";slider.oninput=run(async()=>{localStorage.setItem("radioMix."+p.id,slider.value);value.textContent=slider.value+"%";await routeOutput();});
      label.append(value,slider);
      const tools=el("details","");tools.append(el("summary","Настройки"),label);info.append(tools);
      const watch=el("button","Смотреть");watch.className="watch";watch.hidden=true;
      watch.onclick=()=>{const peer=peers.get(p.id);if(peer){toggleWatch(peer,!peer.watching);watch.textContent=peer.watching?"Закрыть просмотр":"Смотреть";}};info.append(watch);
      const verify=el("button","Сверить код");verify.onclick=run(()=>showCallCode(p.id,p.name));tools.append(verify);
    }by("callPeople").append(card);callCards.set(p.id,card);
  }
}
setInterval(()=>{
  if(screen)by("viewerCount").textContent="Зрителей: "+[...peers.values()].filter(p=>p.subscribed).length;
  for(const [id,card] of callCards){
    const own=id===user.id,p=peers.get(id),flags=own?localStatus():p?.flags||{};
    const button=card.querySelector(".watch");
    if(button){button.hidden=!flags.sharing;button.textContent=p?.watching?"Закрыть просмотр":"Смотреть";}
    const level=(own?localMeter:p?.meter)?.level()||0;
    const speaking=!flags.muted && level>.055;
    card.dataset.speaking=speaking;
    card.style.setProperty("--voice-level",speaking?Math.min(1,level*1.6).toFixed(2):"0");
    const labels=[flags.muted?"Микрофон выкл.":speaking?"Говорит":"В канале"];
    if(flags.deaf)labels.push("Звук выкл.");if(flags.sharing)labels.push("Показывает экран");
    const label=card.querySelector("small"),text=labels.join(" · ");if(label.textContent!==text)label.textContent=text;
  }
},100);
async function routeOutput(){
  await Promise.all([...by("media").querySelectorAll("audio")].map(n=>applyOutput(n,deaf)));
  for(const p of peers.values())displayPlayer(p);
}
setupSound({
  getMic:()=>mic,
  async changeMic(){
    const previous=mic, next=await openMic();
    if(mic!==previous || !voice){closeStream(next);return;}
    next.getAudioTracks()[0].enabled=previous.getAudioTracks()[0].enabled;
    mic=next;
    try{await replace();}catch(e){mic=previous;closeStream(next);await replace();throw e;}
    localMeter?.close();localMeter=meter(next);closeStream(previous);
  },
  updateOutput:routeOutput
});
by("deafen").onclick=run(async()=>{deaf=!deaf;cue(deaf?"deafen-on":"deafen-off");publishStatus();await routeOutput();});
function dispose(id){
  const p=peers.get(id);if(!p)return;
  collapsePlayer(p.player);
  if(by("verifyDialog").dataset.peer===String(id))by("verifyDialog").close();
  p.meter?.close();p.pc.close();for(const node of p.nodes)node.remove();peers.delete(id);
}
async function leave(){
  const old=sid;if(voice)cue("voice-leave");voice=null;version++;updateTray();
  for(const id of peers.keys())dispose(id);
  for(const stream of [screen,mic])closeStream(stream);
  localMeter?.close();localMeter=null;showPeople([]);by("preview").srcObject=null;by("casting").hidden=true;screen=mic=null;by("controls").hidden=true;
  await api("voice",{sid:old,rid:null});
}
async function connect(c){
  if(voice===c.id)return;
  if(!navigator.mediaDevices)throw Error("Для звонка открой приложение через HTTPS или localhost.");
  if(voice)await leave();
  const stream=await openMic();
  try{ice=(await api("voice",{rid:c.id})).iceServers;}catch(e){closeStream(stream);throw e;}
  cue("voice-join");mic=stream;localMeter=meter(mic);voice=c.id;publishStatus();version++;notify("");by("controls").hidden=false;by("callName").textContent=c.name;
  by("mute").textContent="Выключить микрофон";by("share").textContent="Показать экран";
  await refresh();
}
const presets={
  low:{width:854,height:480,fps:20,mbps:1},
  normal:{width:1280,height:720,fps:30,mbps:2.5},
  high:{width:1920,height:1080,fps:30,mbps:4},
  smooth:{width:1920,height:1080,fps:60,mbps:6},
  qhd:{width:2560,height:1440,fps:60,mbps:16},
  broadcast:{width:2560,height:1440,fps:60,mbps:21},
  direct:{width:2560,height:1440,fps:60,mbps:32}
};
const quality=by("quality");
for(const [key,preset] of Object.entries(presets)){
  quality.add(new Option(preset.height+"p · "+preset.fps+" FPS · "+preset.mbps+" Мбит/с"+(key==="direct"?" · прямой канал":""),key));
}
quality.value=Object.hasOwn(presets,localStorage.radioQuality)?localStorage.radioQuality:"normal";
function videoLimits(){
  const {width,height,fps}=presets[quality.value];
  return {width:{ideal:width,max:width},height:{ideal:height,max:height},frameRate:{ideal:fps,max:fps}};
}
async function limitSender(peer){
  const sender=peer.slots[1]?.sender;
  if(!sender?.track || peer.pc.signalingState!=="stable" || !peer.pc.remoteDescription)return;
  const params=sender.getParameters();
  if(!params.encodings?.length)return;
  const {mbps,fps}=presets[quality.value];
  params.degradationPreference=presets[quality.value].height>=1440?"maintain-resolution":"balanced";
  for(const encoding of params.encodings){encoding.maxBitrate=mbps*1000000;encoding.maxFramerate=fps;}
  await sender.setParameters(params);
}
async function updateQuality(){
  if(!screen)return;
  await screen.getVideoTracks()[0].applyConstraints(videoLimits());
  for(const peer of peers.values())await limitSender(peer);
}
quality.onchange=run(async()=>{
  quality.disabled=true;
  try{await updateQuality();localStorage.radioQuality=quality.value;}
  catch(e){quality.value=localStorage.radioQuality||"normal";await updateQuality();throw e;}
  finally{quality.disabled=false;}
});
function syncTracks(p){
  async function apply(){
    if(p.pc.signalingState==="closed")return;
    const source=p.subscribed?screen:null;
    const tracks=[mic?.getAudioTracks()[0],source?.getVideoTracks()[0],source?.getAudioTracks()[0]];
    await Promise.all(p.slots.map((slot,i)=>slot.sender.replaceTrack(tracks[i]||null)));
    if(source)await limitSender(p);
  }
  p.sync=(p.sync||Promise.resolve()).catch(()=>{}).then(apply);
  return p.sync;
}
async function replace(){await Promise.all([...peers.values()].map(syncTracks));}
by("leave").onclick=run(leave);
by("mute").onclick=()=>{const t=mic.getAudioTracks()[0];t.enabled=!t.enabled;cue(t.enabled?"mic-on":"mic-off");by("mute").textContent=t.enabled?"Выключить микрофон":"Включить микрофон";publishStatus();};
async function stopShare(){
  const old=screen;screen=null;broadcastId=null;for(const p of peers.values())p.subscribed=false;
  old?.getTracks().forEach(t=>t.stop());by("casting").hidden=true;by("preview").srcObject=null;
  by("share").textContent="Показать экран";publishStatus();await replace();
}
async function pickScreen(){
  const call=mic;
  let stream;
  try{
    stream=await navigator.mediaDevices.getDisplayMedia({video:{displaySurface:"monitor",...videoLimits()},audio:true,systemAudio:"include",monitorTypeSurfaces:"include",surfaceSwitching:"include"});
  }catch(e){if(e.name==="NotAllowedError"){notify("Выбор источника отменён или доступ запрещён.");return;}throw e;}
  if(!voice || mic!==call){stream.getTracks().forEach(t=>t.stop());return;}
  const old=screen;screen=stream;if(!old)broadcastId=crypto.randomUUID();
  try{await replace();await updateQuality();}catch(e){screen=old;stream.getTracks().forEach(t=>t.stop());await replace();throw e;}
  old?.getTracks().forEach(t=>t.stop());
  const video=stream.getVideoTracks()[0];
  video.onended=run(()=>screen===stream && stopShare());
  by("gameSound").disabled=!stream.getAudioTracks().length;by("gameSound").textContent="Выключить звук игры";by("casting").hidden=false;by("preview").srcObject=new MediaStream([video]);
  by("sourceName").textContent="Вы показываете: "+video.label+(stream.getAudioTracks().length?" · со звуком":" · без звука");
  cue("stream-start");by("share").textContent="Остановить показ";publishStatus();notify("");
}
by("share").onclick=run(()=>screen?stopShare():pickScreen());
by("switchScreen").onclick=run(pickScreen);
by("gameSound").onclick=()=>{
  const track=screen?.getAudioTracks()[0];if(!track)return;
  track.enabled=!track.enabled;by("gameSound").textContent=track.enabled?"Выключить звук игры":"Включить звук игры";
};
async function makePeer(other,self){
  const pc=new RTCPeerConnection({iceServers:ice,bundlePolicy:"max-bundle"});
  const p={pc,slots:[],nodes:[],pending:[],session:other.session};
  peers.set(other.id,p);
  const signal=payload=>api("signal",{peer:other.id,source:self.session,target:other.session,payload});
  p.signal=signal;
  if(user.id<other.id)statusChannel(p,pc.createDataChannel("voice-status"));
  else pc.ondatachannel=e=>statusChannel(p,e.channel);
  pc.onicecandidate=e=>{if(e.candidate)run(()=>signal({candidate:e.candidate}))();};
  pc.onconnectionstatechange=()=>{if(pc.connectionState==="failed")notify("Прямое соединение не удалось. Проверьте доступность TURN и переподключитесь к каналу.");};
  pc.ontrack=e=>{
    const t=e.track,node=document.createElement(t.kind==="video"?"video":"audio");
    node.autoplay=true;node.playsInline=true;node.controls=t.kind==="video";node.title=other.name;
    node.srcObject=new MediaStream([t]);
    if(t.kind==="audio"){
      node.dataset.peer=other.id;run(()=>applyOutput(node,deaf))();
      if(e.transceiver===pc.getTransceivers()[0]){p.meter?.close();p.meter=meter(node.srcObject);}
    }
    if(t.kind==="video"){
      const player=el("figure","");player.className="streamPlayer";p.player=player;
      node.controls=false;node.muted=true;
      const bar=el("figcaption","");bar.append(el("strong",other.name));
      const sound=el("button","Выключить звук трансляции");sound.onclick=()=>{p.gameMuted=!p.gameMuted;displayPlayer(p);sound.textContent=p.gameMuted?"Включить звук трансляции":"Выключить звук трансляции";};
      const expand=el("button","Во весь экран");expand.className="expand";
      player.onfullscreenchange=()=>expand.textContent=document.fullscreenElement===player?"Свернуть":"Во весь экран";
      expand.onclick=async()=>{
        if(player.classList.contains("theater") || document.fullscreenElement===player){collapsePlayer(player);return;}
        if(!host && player.requestFullscreen){
          try{await player.requestFullscreen();return;}catch{/* Expand inside the window when fullscreen is unavailable. */}
        }
        player.classList.add("theater");expand.textContent="Свернуть";if(host)host.postMessage("stream:expand");
      };
      const close=el("button","Закрыть");close.onclick=()=>toggleWatch(p,false);
      bar.append(sound,expand);
      if(document.pictureInPictureEnabled){const mini=el("button","Мини-плеер");mini.onclick=run(()=>document.pictureInPictureElement===node?document.exitPictureInPicture():node.requestPictureInPicture());bar.append(mini);}
      bar.append(close);player.append(node,bar);by("media").append(player);p.nodes.push(player);
    }else{
      if(e.transceiver!==pc.getTransceivers()[0])p.gameAudio=node;
      p.nodes.push(node);by("media").append(node);
    }
    displayPlayer(p);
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
      await limitSender(p);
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
setupFriends(api);
for(const key of ["avatar","frame"])by(key).addEventListener("change",run(async()=>{if(!user)return;await api("profile",{avatar:by("avatar").value,frame:by("frame").value});}));
by("searchButton").onclick=()=>by("searchDialog").showModal();
by("closeSearch").onclick=()=>by("searchDialog").close();
by("searchForm").onsubmit=e=>{e.preventDefault();run(async()=>{
  const results=await api("search",{query:by("query").value.trim()});const list=by("searchResults");list.replaceChildren();
  for(const m of results.messages){const item=el("p","# "+m.channel+" · "+m.name);item.append(messageBody(m.body));list.append(item);}
  if(!results.messages.length)list.append(art("empty-states","no-results","Ничего не найдено"));
})();};
setupKit(async text=>{await api("send",{rid,text});await refresh();});
run(start)();setInterval(run(refresh),1100);
