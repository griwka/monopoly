import {alertDesktop,art,cue,messageBody,setupKit,setupFriends,aloFileType,decorate} from "./kit.js";
import {closeStream,openMic, meter, applyOutput, setupSound, messageFor} from "./sound.js";
const by = id => document.getElementById(id);
const el = (tag, text) => Object.assign(document.createElement(tag), {textContent:text});
let noticeTimer;
const notify = text => {
  clearTimeout(noticeTimer);by("notice").textContent=text;
  if(text)AloMotion.play(by("notice"),"toast-in");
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
function run(fn) { return (...args) => Promise.resolve().then(()=>fn(...args)).catch(err=>{cue("error");notify(messageFor(err));AloMotion.play(by("notice"),"error");}); }
function ask(title, action, kind=false, cancel=true) {
  by("existingLogin").hidden=cancel;by("inviteField").hidden=true;promptAction=action; by("promptTitle").textContent=title; by("kind").hidden=!kind;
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
  by("accountName").value=user.name;by("accountBio").value=user.bio||"";by("accountStatus").value=user.status||"В сети";by("privateBio").checked=!!user.private;
  by("bindLogin").hidden=!!user.bound;by("logout").hidden=!user.bound;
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
  by("membersButton").hidden=by("searchButton").hidden=!id;let name="Alo";
  for(const button of by("serverList").children){
    const selected=Number(button.dataset.id)===id;
    button.setAttribute("aria-current",String(selected));
    if(selected)name=button.title;
  }
  by("spaceName").textContent=name;
  by("brandName").hidden=!id;
  membersKey="";by("memberRows").replaceChildren();membersPanel(!!id && (localStorage.aloMembers==="on" || (!localStorage.aloMembers && innerWidth>=1050)));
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
async function uploadFile(file,peer=null){
  const target=peer?{peer}:{sid,rid};if(!file || (!peer&&!rid))return;
  if(!file.size || file.size>8*1024*1024)throw Error("Выберите файл от 1 байта до 8 МиБ.");
  const content=await new Promise((ok,fail)=>{const reader=new FileReader();reader.onload=()=>ok(reader.result.split(",")[1]);reader.onerror=()=>fail(reader.error);reader.readAsDataURL(file);});
  by("transferArt").hidden=false;by("transferArt").replaceChildren(art("motion","file-transfer"));
  try{notify("Отправляем файл…");await api(peer?"direct_upload":"upload",{...target,name:file.name,content});cue("file-complete");notify("");await refresh();}finally{by("transferArt").hidden=true;}
}
by("file").onchange=run(async()=>{const f=by("file").files[0];by("file").value="";await uploadFile(f);});
const compose=by("composer");
compose.ondragover=e=>{if(e.dataTransfer.types.includes("Files")){e.preventDefault();compose.classList.add("alo-drop-active");}};
compose.ondragleave=e=>{if(!compose.contains(e.relatedTarget))compose.classList.remove("alo-drop-active");};
compose.ondrop=e=>{const files=Array.from(e.dataTransfer.files);run(async()=>{for(const file of files)await uploadFile(file);})();};
compose.addEventListener("drop",e=>{e.preventDefault();compose.classList.remove("alo-drop-active");});
function saveBlob(blob,filename){
      const url=URL.createObjectURL(blob),link=el("a","");
      link.href=url;link.download=filename;
      if(host){
        pendingSaves.set(url,()=>{pendingSaves.delete(url);link.click();});
        host.postMessage("save\n"+url+"\n"+filename);
      }else link.click();
      setTimeout(()=>{
        if(pendingSaves.delete(url))notify("Не удалось начать загрузку. Нажми «Сохранить» ещё раз.");
        URL.revokeObjectURL(url);
      },30000);
    }

function attachment(m,peer=null){
  const box=el("div",""),target=peer?{peer,mid:m.id}:{sid,rid,mid:m.id};
  const imageType=({"png":"png","jpg":"jpeg","jpeg":"jpeg","webp":"webp","gif":"gif"})[m.filename.toLowerCase().split(".").pop()];
  const button=el("button",(imageType?"Открыть фото":"Скачать")+" · "+m.filename+" · "+Math.ceil(m.bytes/1024)+" КиБ");
  button.prepend(art("file-types",aloFileType(m.filename)));
  button.onclick=run(async()=>{
    const result=await api(peer?"direct_download":"download",target);
    const bytes=Uint8Array.from(atob(result.content),c=>c.charCodeAt(0));
    const blob=new Blob([bytes],{type:imageType?"image/"+imageType:"application/octet-stream"});
    const save=()=>saveBlob(blob,m.filename);
    if(imageType){
      const img=el("img","");img.alt=m.filename;img.className="chatPhoto";
      img.src="data:image/"+imageType+";base64,"+result.content;
      const download=el("button","Сохранить "+m.filename);download.onclick=save;box.replaceChildren(img,download);
    }else save();
  });box.append(button);return box;
}
let replyId=null,replyRoom=null,lastTyping=0;
function clearReply(){replyId=replyRoom=null;by("replyStrip").hidden=true;}
by("cancelReply").onclick=clearReply;
by("message").oninput=()=>{if(rid && Date.now()-lastTyping>1800){lastTyping=Date.now();api("typing",{rid}).catch(()=>{});}};
by("keepMessage").onclick=()=>by("deleteDialog").close();
function reaction(button,m){
  button.dataset.on=m.liked?"1":"0";button.setAttribute("aria-pressed",String(!!m.liked));
  button.textContent="♥ "+m.likes;button.title="Реакция";button.setAttribute("aria-label","Реакция");
}
by("composer").onsubmit=e=>{e.preventDefault();run(async()=>{
  const text=by("message").value;if(!text.trim())return;
  await api("send",{rid,text,reply:replyRoom===rid?replyId:null});clearReply();if(by("message").value===text)by("message").value=""; await refresh();
})();};
function mentionsMe(text){
  const value=text.toLocaleLowerCase(),needle="@"+user.name.toLocaleLowerCase();
  for(let at=value.indexOf(needle);at>=0;at=value.indexOf(needle,at+1)){
    if(!/[\p{L}\p{N}_]/u.test(value[at-1]||"") && !/[\p{L}\p{N}_]/u.test(value[at+needle.length]||""))return true;
  }
  return false;
}
function draw(state) {
  if(replyRoom!==rid)clearReply();
  const names=state.typing||[];by("typingState").hidden=!names.length;by("typingNames").textContent=names.join(", ")+" печатает…";
  channels=state.rooms;
  if(state.spaceName && by("spaceName").textContent!==state.spaceName){
    by("spaceName").textContent=state.spaceName;
    const selected=by("serverList").querySelector('[aria-current=true]');
    if(selected){selected.title=state.spaceName;selected.setAttribute("aria-label",state.spaceName);selected.textContent=initials(state.spaceName);}
  }
  by("channelSpace").textContent=state.spaceName;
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
    if(!sameRoom){h.replaceChildren();if(current){const intro=el("header","");intro.className="channelIntro";intro.append(art("interface","text-channel"),el("h2","Добро пожаловать в #"+current.name));h.append(intro);}AloMotion.play(h,"channel-in");}
    const existing=new Map([...h.querySelectorAll("article")].map(node=>[Number(node.dataset.mid),node]));
    const lastId=existing.size?Math.max(...existing.keys()):0;
    const roomWasOpen=sameRoom && lastChat!==null;
    h.querySelector(".empty")?.remove();h.dataset.room=rid;lastChat=chatKey;
    for(const m of state.messages){
      const prior=existing.get(m.id);
      if(prior){prior.querySelector("b").textContent=m.name;const quote=prior.querySelector("blockquote");if(quote&&!m.quote)quote.remove();reaction(prior.querySelector('.react'),m);decorate(prior.querySelector('.avatar'),m.avatar,m.frame);existing.delete(m.id);continue;}
      const a=el("article","");
      a.dataset.mid=m.id;
      if(roomWasOpen && m.id>lastId){a.className=m.uid===user.id?"alo-message-out":"alo-message-in";if(m===state.messages.at(-1) && m.uid!==user.id && user.status!=="Не беспокоить")alertDesktop("message");if(m===state.messages.at(-1))cue(m.uid===user.id?"message-out":mentionsMe(m.body)?"mention":"message-in");}
      const avatar=el("span",initials(m.name));avatar.className="avatar";decorate(avatar,m.avatar,m.frame);
      avatar.setAttribute("aria-hidden","true");
      const body=el("div","");
      const sent=new Date(m.stamp*1000);
      const time=el("time",sent.toLocaleTimeString("ru",{hour:"2-digit",minute:"2-digit"}));
      time.dateTime=sent.toISOString();time.title=sent.toLocaleString("ru");
      body.append(el("b",m.name),time,m.filename?attachment(m):messageBody(m.body));
      if(m.quote)body.insertBefore(el("blockquote",m.quote),body.children[2]);
      const tools=el("div","");tools.className="msgTools";
      const like=el("button","");like.className="react";reaction(like,m);like.onclick=run(async()=>{await api("react",{mid:m.id,rid,on:like.dataset.on!=="1"});cue("reaction");AloMotion.play(like,"reaction");await refresh();});
      const reply=el("button","Ответить");reply.onclick=()=>{replyId=m.id;replyRoom=rid;by("replyExcerpt").textContent=m.name+" · "+m.body.slice(0,100);by("replyStrip").hidden=false;by("message").focus();};
      tools.append(like,reply);
      if(m.uid===user.id){
        const del=el("button","Удалить");del.onclick=()=>{by("deleteDialog").showModal();by("confirmDelete").onclick=run(async()=>{await api("delete_message",{mid:m.id,rid});by("deleteDialog").close();await AloMotion.play(a,"delete");await refresh();});};tools.append(del);
      }
      body.append(tools);
      a.append(avatar,body);h.append(a);
    }
    if(roomWasOpen && lastId && state.messages.at(-1)?.id>lastId && state.messages.at(-1)?.uid!==user.id){by("messageActivity").replaceChildren(art("motion","new-message"));by("messageActivity").animate([{opacity:1},{opacity:0}],{duration:1200,fill:"forwards"});}
    for(const obsolete of existing.values())obsolete.remove();
    if(!state.messages.length && current)h.append(emptyState("# "+current.name,"Здесь пока тихо. Напиши первое сообщение.","#"));
    if(atBottom)h.scrollTop=h.scrollHeight;
  }
}
async function refresh(){
  if((!sid && !privateRoom) || polling)return;
  polling=true;
  try{
    const at=version;
    const state=sid?await api("state",{rid}):null;
    updateTray();
    if(at!==version)return;
    if(by("notice").dataset.network){delete by("notice").dataset.network;notify("");}
    if(state && !rid)rid=state.rooms.find(c=>c.kind==="text")?.id;
    if(state)draw(state);
    if(voice){const active=privateRoom?await api("state",{sid:privateRoom,rid:null}):state;
      if(at!==version || !active)return;showPeople(active.people);await synchronize(active);}
  }catch(error){if(!by("notice").dataset.network){by("notice").dataset.network="1";by("notice").replaceChildren(art("motion","network-error"),document.createTextNode(messageFor(error)));}updateTray(false);}
  finally{polling=false;}
}
let broadcastId=null;
let privateRoom=null,ringKey=null,ringBusy=false,ignoredRing=null,joinIntent=null;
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
  by("share").classList.toggle("alo-live",state.sharing);
  if(voice)motion(state.muted?"muted":"connected",state.muted?"Микрофон выключен":"В голосовом канале");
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
    card.dataset.speaking=speaking;card.querySelector("i").classList.toggle("alo-speaking",speaking);
    if(own && speaking)motion("voice-active","Вы говорите");
    else if(own && by("motionState").dataset.state==="voice-active")motion(flags.muted?"muted":"connected",flags.muted?"Микрофон выключен":"В голосовом канале");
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
  stopRecording();cameraActive=false;by("camera").textContent="Камера";by("camera").setAttribute("aria-pressed","false");const old=privateRoom||sid,key=privateRoom;privateRoom=null;if(voice)cue(key?"call-ended":"voice-leave");if(screen)cue("stream-stop");voice=null;version++;updateTray();
  for(const id of peers.keys())dispose(id);
  for(const stream of [screen,mic])closeStream(stream);
  localMeter?.close();localMeter=null;showPeople([]);by("preview").srcObject=null;by("casting").hidden=true;screen=mic=null;by("controls").hidden=true;by("motionState").hidden=true;
  if(key){ignoredRing=key;await api("hangup",{key}).catch(()=>{});}else await api("voice",{sid:old,rid:null});
}
async function connect(c,privateKey=null){
  if(voice===c.id)return;
  if(!navigator.mediaDevices)throw Error("Для звонка открой приложение через HTTPS или localhost.");
  if(voice)await leave();
  motion("connecting","Подключение микрофона");
  const stream=await openMic();
  try{ice=(await api("voice",{sid:privateKey||sid,rid:c.id})).iceServers;privateRoom=privateKey;}catch(e){closeStream(stream);throw e;}
  if(ptt.checked)stream.getAudioTracks()[0].enabled=false;by("mute").disabled=ptt.checked;if(!privateKey)cue("voice-join");mic=stream;localMeter=meter(mic);voice=c.id;publishStatus();version++;notify("");by("controls").hidden=false;by("callName").textContent=c.name;
  by("mute").textContent=ptt.checked?"Микрофон · удерживай V":"Выключить микрофон";by("share").textContent="Показать экран";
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
const ptt=by("ptt");
ptt.checked=localStorage.aloPtt==="on";
function transmit(on){
  const t=mic?.getAudioTracks()[0];if(!t || t.enabled===on)return;
  t.enabled=on;by("mute").textContent=on?"Выключить микрофон":"Включить микрофон";publishStatus();
}
ptt.onchange=()=>{localStorage.aloPtt=ptt.checked?"on":"off";if(ptt.checked)transmit(false);by("mute").disabled=ptt.checked;};
document.addEventListener("keydown",e=>{if(voice&&ptt.checked&&e.code==="KeyV"&&!e.repeat&&!e.ctrlKey&&!e.metaKey&&!e.altKey&&!e.target.closest("input,textarea,select,[contenteditable=true]"))transmit(true);});
document.addEventListener("keyup",e=>{if(ptt.checked&&e.code==="KeyV")transmit(false);});
window.addEventListener("blur",()=>{if(ptt.checked)transmit(false);});
let statsPending=false;
setInterval(async()=>{
  if(statsPending||!voice||!by("networkInfo").open)return;
  statsPending=true;
  try{
    const lines=await Promise.all([...peers.values()].map(async p=>{
      const stats=await p.pc.getStats(),transport=[...stats.values()].find(s=>s.type==="transport"),pair=stats.get(transport?.selectedCandidatePairId);
      if(!pair)return p.name+" · соединение устанавливается";
      const relay=[pair.localCandidateId,pair.remoteCandidateId].some(id=>stats.get(id)?.candidateType==="relay");
      const ms=Number.isFinite(pair.currentRoundTripTime)?Math.round(pair.currentRoundTripTime*1000)+" мс":"задержка измеряется";
      return p.name+" · "+(relay?"через TURN":"прямое")+" · "+ms;
    }));by("networkStats").textContent=lines.join("\n")||"Ожидание собеседника";
  }catch{by("networkStats").textContent="Данные пока недоступны.";}finally{statsPending=false;}
},2000);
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
let recorder=null,cameraActive=false;
function stopRecording(){if(recorder?.state==="recording")recorder.stop();}
by("record").onclick=run(()=>{
  if(recorder){stopRecording();return;}
  if(!screen || !window.MediaRecorder)throw Error("Запись недоступна на этом устройстве.");
  const parts=[];let bytes=0;
  const r=new MediaRecorder(screen);r.ondataavailable=e=>{if(e.data.size){parts.push(e.data);bytes+=e.data.size;if(bytes>=128*1024*1024 && r.state==="recording"){r.stop();notify("Запись сохранена по достижении 128 МиБ.");}}};
  r.onstop=()=>{cue("record-stop");recorder=null;by("record").textContent="Записать свой показ";if(parts.length)saveBlob(new Blob(parts,{type:r.mimeType}),"Alo-"+Date.now()+(r.mimeType.includes("mp4")?".mp4":".webm"));};
  r.start(1000);recorder=r;by("record").textContent="Остановить запись";cue("record-start");
});
async function stopShare(){
  if(screen)cue("stream-stop");
  stopRecording();
  cameraActive=false;by("camera").setAttribute("aria-pressed","false");by("camera").textContent="Камера";const old=screen;screen=null;broadcastId=null;for(const p of peers.values())p.subscribed=false;
  old?.getTracks().forEach(t=>t.stop());by("casting").hidden=true;by("preview").srcObject=null;
  by("share").textContent="Показать экран";publishStatus();await replace();
}
async function pickScreen(camera=false){
  const call=mic;
  let stream;
  try{
    stream=camera?await navigator.mediaDevices.getUserMedia({video:true,audio:false}):await navigator.mediaDevices.getDisplayMedia({video:{displaySurface:"monitor",...videoLimits()},audio:true,systemAudio:"include",monitorTypeSurfaces:"include",surfaceSwitching:"include"});
  }catch(e){if(e.name==="NotAllowedError"){notify("Выбор источника отменён или доступ запрещён.");return;}throw e;}
  if(!voice || mic!==call){stream.getTracks().forEach(t=>t.stop());return;}
  stopRecording();const old=screen;screen=stream;if(!old)broadcastId=crypto.randomUUID();
  try{await replace();await updateQuality();}catch(e){screen=old;stream.getTracks().forEach(t=>t.stop());await replace();throw e;}
  cameraActive=camera;by("camera").setAttribute("aria-pressed",String(camera));by("camera").textContent=camera?"Выключить камеру":"Камера";
  old?.getTracks().forEach(t=>t.stop());
  const video=stream.getVideoTracks()[0];
  video.onended=run(()=>screen===stream && stopShare());
  by("gameSound").disabled=!stream.getAudioTracks().length;by("gameSound").textContent="Выключить звук игры";by("casting").hidden=false;by("preview").srcObject=new MediaStream([video]);
  by("sourceName").textContent="Вы показываете: "+video.label+(stream.getAudioTracks().length?" · со звуком":" · без звука");
  cue("stream-start");by("share").textContent=camera?"Показать экран":"Остановить показ";publishStatus();notify("");
}
by("share").onclick=run(()=>screen && !cameraActive?stopShare():pickScreen());
by("switchScreen").onclick=run(()=>pickScreen());
by("camera").onclick=run(()=>screen && cameraActive?stopShare():pickScreen(true));
by("gameSound").onclick=()=>{
  const track=screen?.getAudioTracks()[0];if(!track)return;
  track.enabled=!track.enabled;by("gameSound").textContent=track.enabled?"Выключить звук игры":"Включить звук игры";
};
async function makePeer(other,self){
  const pc=new RTCPeerConnection({iceServers:ice,bundlePolicy:"max-bundle"});
  const p={pc,name:other.name,slots:[],nodes:[],pending:[],session:other.session};
  peers.set(other.id,p);
  const signalSid=privateRoom||sid;
  const signal=payload=>api("signal",{sid:signalSid,peer:other.id,source:self.session,target:other.session,payload});
  p.signal=signal;
  if(user.id<other.id)statusChannel(p,pc.createDataChannel("voice-status"));
  else pc.ondatachannel=e=>statusChannel(p,e.channel);
  pc.onicecandidate=e=>{if(e.candidate)run(()=>signal({candidate:e.candidate}))();};
  pc.onconnectionstatechange=()=>{if(["failed","disconnected"].includes(pc.connectionState) && !p.lost){p.lost=true;cue("connection-lost");}if(pc.connectionState==="connected"){if(p.lost)cue("reconnected");else if(privateRoom && !p.everConnected)cue("call-connected");p.everConnected=true;p.lost=false;}if(pc.connectionState==="disconnected")motion("reconnecting","Связь прервалась");if(pc.connectionState==="connected")publishStatus();if(pc.connectionState==="failed")motion("network-error","Ошибка соединения");if(pc.connectionState==="failed")notify("Прямое соединение не удалось. Проверьте доступность TURN и переподключитесь к каналу.");};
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
function motion(id,label){
  const n=by("motionState");if(n.dataset.state!==id){n.replaceChildren(art("motion",id),document.createTextNode(label));n.dataset.state=id;}
  n.hidden=false;
}
let newestDm=null,previousRequests=null;
async function renderRing(r){
  if(r.requests){if(previousRequests && r.requests.some(id=>!previousRequests.has(id)) && user.status!=="Не беспокоить")cue("friend-request");previousRequests=new Set(r.requests);}
  if(r.declined && r.declined===ringKey)cue("call-declined");
  if(r.unread!==undefined){by("unreadDm").textContent=r.unread||"";by("contacts").title=r.unread?"Непрочитанные сообщения: "+r.unread:"Друзья и личные сообщения";
    if(newestDm!==null && r.latest>newestDm && user.status!=="Не беспокоить"){cue("dm");alertDesktop("message");}
    newestDm=Math.max(newestDm||0,r.latest||0);
  }
  if(!r.key){joinIntent=null;ringKey=null;by("ringDialog").close();if(privateRoom)await leave();return;}
  if(r.key===ignoredRing)return;
  if(r.accepted){
    by("ringDialog").close();
    if(joinIntent===r.key && privateRoom!==r.key){
      try{await connect({id:r.key,name:r.name},r.key);}
      catch(e){await api("hangup",{key:r.key}).catch(()=>{});throw e;}
    }
    return;
  }
  if(!r.incoming && joinIntent!==r.key)return;
  if(ringKey!==r.key){
    ringKey=r.key;by("ringName").textContent=r.incoming?"Звонит "+r.name:"Вызов · "+r.name;
    by("ringArt").classList.toggle("alo-ring",r.incoming);by("ringArt").replaceChildren(art("motion",r.incoming?"incoming-call":"connecting"));
    by("answer").hidden=!r.incoming;cue(r.incoming?"incoming-call":"outgoing-call");
    if(r.incoming && user.status!=="Не беспокоить")alertDesktop("call");by("ringDialog").showModal();
  }
}
async function ringAction(action,data){
  if(ringBusy){if(action==="ring")return;while(ringBusy)await new Promise(ok=>setTimeout(ok,40));}
  ringBusy=true;try{const result=await api(action,data);if(action==="hangup" && !by("answer").hidden)cue("call-declined");if(action==="dial" || action==="answer")joinIntent=result.key;await renderRing(result);}finally{ringBusy=false;}
}
by("answer").onclick=run(()=>ringAction("answer",{key:ringKey}));
by("hangup").onclick=run(()=>ringAction("hangup",{key:ringKey}));
by("ringDialog").oncancel=e=>{e.preventDefault();by("hangup").click();};
setInterval(()=>{if(user&&!ringBusy)ringAction("ring",{}).catch(()=>{});},1500);
let binding=false;
function loginDialog(bind){binding=bind;by("loginForm").reset();by("loginPass").minLength=bind?12:1;by("loginPass").autocomplete=bind?"new-password":"current-password";by("loginTitle").textContent=bind?"Вход на другом устройстве":"Войти в Alo";by("loginError").textContent="";by("loginDialog").showModal();}
by("existingLogin").onclick=()=>loginDialog(false);by("bindLogin").onclick=()=>loginDialog(true);by("cancelLogin").onclick=()=>by("loginDialog").close();
by("loginForm").onsubmit=async e=>{e.preventDefault();const button=e.submitter;button.disabled=true;try{
  const result=await api(binding?"bind_login":"login",{login:by("loginName").value,password:by("loginPass").value});
  if(binding){user.bound=true;by("bindLogin").hidden=true;by("logout").hidden=false;}
  else{token=result.token;localStorage.radioToken=token;by("dialog").close();await enter();}
  by("loginPass").value="";by("loginDialog").close();
}catch(error){by("loginError").textContent=messageFor(error);}finally{button.disabled=false;}};
by("logout").onclick=run(async()=>{if(voice)await leave();await api("logout");localStorage.removeItem("radioToken");location.reload();});
by("accountForm").onsubmit=e=>{e.preventDefault();run(async()=>{const fields={name:by("accountName").value,bio:by("accountBio").value,status:by("accountStatus").value,private:by("privateBio").checked};
  await api("account",fields);Object.assign(user,fields);by("profile").textContent=user.name;by("myAvatar").textContent=initials(user.name);by("soundMessage").textContent="Профиль сохранён.";cue("success");AloMotion.play(by("soundMessage"),"success");})();};
let membersKey="",membersBusy=false;
async function loadMembers(){
  if(!sid||by("membersDialog").hidden||membersBusy)return;
  membersBusy=true;const target=sid;
  try{
    const result=await api("members");if(target!==sid)return;
    const key=JSON.stringify(result);if(key===membersKey)return;membersKey=key;
    const rows=by("memberRows");rows.replaceChildren();
    for(const online of [true,false]){
      const group=result.people.filter(p=>p.online===online);if(!group.length)continue;
      rows.append(el("h3",(online?"В сети":"Не в сети")+" · "+group.length));
      for(const p of group){
        const row=el("details",""),head=el("summary",""),pic=el("span",initials(p.name));pic.className="avatar";decorate(pic,p.avatar,p.frame);
        head.append(pic,el("span",p.name));row.append(head,el("p",[p.status,p.bio].filter(Boolean).join(" · ") || "Описание не указано"));rows.append(row);
      }
    }
    by("storageSize").textContent="Файлы · "+(result.bytes/1048576).toFixed(1)+" МиБ";
  }finally{membersBusy=false;}
}
function membersPanel(on){by("membersDialog").hidden=!on;document.body.classList.toggle("withMembers",on);by("membersButton").setAttribute("aria-expanded",String(on));if(on){AloMotion.play(by("membersDialog"),"drawer-in");run(loadMembers)();}}
by("membersButton").onclick=()=>{const on=by("membersDialog").hidden;localStorage.aloMembers=on?"on":"off";membersPanel(on);};
by("closeMembers").onclick=()=>{localStorage.aloMembers="off";membersPanel(false);};
setInterval(run(loadMembers),5000);
by("profileButton").onclick=()=>{by("soundSettings").click();by("tab-accountDetails").click();by("accountName").focus();};
setupFriends(api,async peer=>{by("friendsDialog").close();await ringAction("dial",{peer});},attachment,uploadFile);
for(const key of ["avatar","frame"])by(key).addEventListener("change",run(async()=>{if(!user)return;await api("profile",{avatar:by("avatar").value,frame:by("frame").value});}));
by("searchButton").onclick=()=>{by("searchContext").hidden=true;by("searchDialog").showModal();by("query").focus();};
by("closeSearch").onclick=()=>by("searchDialog").close();
by("searchForm").onsubmit=e=>{e.preventDefault();run(async()=>{
  const results=await api("search",{query:by("query").value.trim()});const list=by("searchResults");list.replaceChildren();
  for(const m of results.messages){const item=el("p","# "+m.channel+" · "+m.name);const go=el("button","Перейти");go.onclick=run(async()=>{rid=m.rid;version++;await refresh();const found=by("history").querySelector('[data-mid="'+m.id+'"]');
    if(found){by("searchDialog").close();found.scrollIntoView({block:"center"});AloMotion.play(found,"highlight");return;}
    const context=await api("around",{rid:m.rid,mid:m.id});const panel=by("searchContext");panel.hidden=false;panel.replaceChildren(el("h3","# "+m.channel));
    for(const msg of context.messages){const line=el("div","");line.append(el("b",msg.name),messageBody(msg.body));panel.append(line);if(msg.id===m.id)AloMotion.play(line,"highlight");}
    panel.scrollIntoView({block:"end"});});item.append(messageBody(m.body),go);list.append(item);}
  if(!results.messages.length)list.append(art("empty-states","no-results","Ничего не найдено"));
})();};
setupKit(async text=>{await api("send",{rid,text});await refresh();});
by("notice").replaceChildren(art("motion","loading"),document.createTextNode("Подключаем Alo…"));
run(async()=>{await start();notify("");})();setInterval(run(refresh),1100);
