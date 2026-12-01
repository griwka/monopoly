import {assets,themes} from "./kit-assets.js";
const by=id=>document.getElementById(id);
export function art(group,id,alt=""){
  const img=new Image();img.src=assets[group][id];img.alt=alt;return img;
}
const soundGroups={
  "Звонки":{"incoming-call":"Входящий вызов","outgoing-call":"Исходящий вызов","call-connected":"Соединение установлено","call-declined":"Вызов отклонён","call-ended":"Звонок завершён","voice-join":"Вход в голосовой канал","voice-leave":"Выход из голосового канала"},
  "Чат":{"message-in":"Получено сообщение","message-out":"Сообщение отправлено","dm":"Личное сообщение","mention":"Упоминание моего имени","friend-request":"Заявка в друзья","reaction":"Реакция","file-complete":"Файл передан"},
  "Микрофон и трансляция":{"mic-on":"Микрофон включён","mic-off":"Микрофон выключен","deafen-on":"Звук выключен","deafen-off":"Звук включён","stream-start":"Начало показа","stream-stop":"Конец показа","record-start":"Начало записи","record-stop":"Конец записи"},
  "Приложение":{"startup":"Запуск Alo","ui-click":"Нажатие кнопки","success":"Успешное действие","error":"Ошибка","connection-lost":"Потеря соединения","reconnected":"Связь восстановлена"}
};
function cueVolume(){
  const raw=localStorage.getItem("aloCueVolume"),n=raw===null?8:Number(raw);
  return Number.isFinite(n)?Math.min(100,Math.max(0,n)):8;
}
export function cue(event,preview=false){
  const level=cueVolume();
  if(!level || !assets.sounds[event] || (!preview && localStorage.getItem("alo.sound."+event)==="off"))return;
  const audio=new Audio(assets.sounds[event]);audio.volume=level/100;return audio.play().catch(error=>{if(event==="startup" && !preview && error.name==="NotAllowedError" && !navigator.userActivation?.hasBeenActive)window.addEventListener("click",()=>cue("startup"),{once:true});});
}
function setupCueControls(){
  const volume=by("cueVolume"),readout=by("cuePercent");
  volume.value=cueVolume();readout.value=volume.value+"%";
  volume.oninput=()=>{localStorage.aloCueVolume=volume.value;readout.value=volume.value+"%";};
  volume.onchange=()=>cue("success",true);
  for(const [group,entries] of Object.entries(soundGroups)){
    const section=document.createElement("details"),summary=document.createElement("summary");summary.textContent=group;section.append(summary);
    for(const [event,name] of Object.entries(entries)){
      const row=document.createElement("div"),label=document.createElement("label"),check=document.createElement("input"),listen=document.createElement("button");
      check.type="checkbox";check.checked=localStorage.getItem("alo.sound."+event)!=="off";check.dataset.sound=event;
      check.onchange=()=>localStorage.setItem("alo.sound."+event,check.checked?"on":"off");
      label.append(check,document.createTextNode(name));listen.type="button";listen.textContent="▶";listen.setAttribute("aria-label","Прослушать: "+name);
      listen.onclick=()=>cue(event,true);row.append(label,listen);section.append(row);
    }
    by("soundEvents").append(section);
  }
  document.addEventListener("click",e=>{if(e.isTrusted && e.target.closest("button") && !e.target.closest("#alertsPage"))cue("ui-click");},true);
  cue("startup");
}
function choice(id,options,apply){
  const field=by(id);
  for(const [key,label] of options)field.add(new Option(label,key));
  const saved=localStorage.getItem("alo."+id);
  if(options.some(([key])=>key===saved))field.value=saved;
  apply(field.value);
  field.onchange=()=>{localStorage.setItem("alo."+id,field.value);apply(field.value);};
}
function background(node,group,id){
  node.style.backgroundImage=id?'url("'+assets[group][id]+'")':"";
}
export function setupKit(send){
  const root=document.documentElement;
  choice("theme",[["original","Alo Original"],...Object.entries(themes).filter(([id])=>id!=="original").map(([id,t])=>[id,t.name])],id=>{
    const t=themes[id];for(const [key,value] of Object.entries(t.colors))root.style.setProperty("--"+(key==="bg"?"main":key),value);
    root.style.colorScheme=t.mode;root.dataset.theme=id;
  });
  const choices=g=>[["","По умолчанию"],...Object.keys(assets[g]).map(k=>[k,k.replaceAll("-"," ")])];
  choice("avatar",choices("avatars"),id=>{background(by("myAvatar"),"avatars",id);by("myAvatar").classList.toggle("decorated",!!id);});
  choice("frame",choices("frames"),id=>by("myAvatar").style.setProperty("--frame",id?'url("'+assets.frames[id]+'")':"none"));
  choice("cover",choices("server-backgrounds"),id=>background(document.querySelector(".banner .echoArt"),"server-backgrounds",id));
  setupCueControls();
  const picker=by("picker");
  by("openPicker").onclick=()=>picker.showModal();
  by("closePicker").onclick=()=>picker.close();
  for(const group of ["emoji","stickers"]){
    for(const id of Object.keys(assets[group])){
      const btn=document.createElement("button");btn.title=id;btn.append(art(group,id,id));
      btn.onclick=async()=>{btn.disabled=true;try{await send(":"+group+"/"+id+":");picker.close();}catch{by("pickerError").textContent="Не удалось отправить. Попробуй ещё раз.";}finally{btn.disabled=false;}};
      by(group).append(btn);
    }
  }
  for(const [id,g,k] of [["mute","voice-stream","mic"],["deafen","voice-stream","headphones"],["share","voice-stream","screen-share"],["leave","voice-stream","hangup"],["callSize","voice-stream","participants"],["invite","interface","invite"]])
    by(id).style.setProperty("--glyph",'url("'+assets[g][k]+'")');
  for(const [selector,group,id,compact] of [
    ["#profileButton","interface","profile",true],["#contacts","interface","friends",true],["#create","interface","create",true],["#join","interface","link",true],
    ["#soundSettings","interface","settings",true],["#menu","interface","channel-list",true],["#searchButton","interface","search"],
    ["#membersButton","voice-stream","participants"],["#camera","voice-stream","camera"],["#record","voice-stream","record"],
    ["#openPicker","interface","emoji",true],["#composer button[type]:not(#openPicker)","interface","send",true],
    ["#composer button[aria-label=Отправить]","interface","send",true],["#switchScreen","voice-stream","window-select"],
    ["#manage","settings","moderation"],["#add","interface","create"],["#bindLogin","settings","password"],["#logout","interface","logout"]
  ]){
    const button=document.querySelector(selector);if(!button)continue;
    if(compact)button.replaceChildren();
    button.prepend(art(group,id));button.classList.add("kitAction","alo-press");
  }
  const badge=document.createElement("small");badge.id="unreadDm";by("contacts").append(badge);
  by("typingArt").append(art("motion","typing"));
  document.querySelector(".brand").src=assets.motion.logo;
  const motion=by("motionEnabled");motion.checked=localStorage.aloMotion!=="off";
  function applyMotion(){AloMotion.setMotion(motion.checked);localStorage.aloMotion=motion.checked?"on":"off";}
  applyMotion();motion.onchange=applyMotion;
  by("notifications").checked=localStorage.aloNotify==="on";by("notifications").onchange=async e=>{
    if(e.target.checked && !window.chrome?.webview && (!window.Notification || await Notification.requestPermission()!=="granted"))e.target.checked=false;
    localStorage.aloNotify=e.target.checked?"on":"off";
  };
  const settingsPages=[["audioPage","Голос и видео","voice-video"],["accountDetails","Аккаунт","account"],["appearance","Оформление","appearance"],["alertsPage","Уведомления","notifications"],["keysPage","Клавиши","shortcuts"]];
  for(const [id,title,icon] of settingsPages){
    const button=document.createElement("button");button.id="tab-"+id;button.setAttribute("aria-controls",id);button.setAttribute("aria-pressed",String(id==="audioPage"));button.append(art("settings",icon),document.createTextNode(title));
    by("preferencesNav").append(button);
    button.onclick=()=>{for(const [other] of settingsPages){by(other).hidden=id!==other;by("tab-"+other).setAttribute("aria-pressed",String(id===other));}by("soundMessage").textContent="";AloMotion.play(by(id),"fade-in");};
  }
  by("soundSettings").addEventListener("click",()=>by("tab-audioPage").click());
  by("networkInfo").querySelector("summary").prepend(art("voice-stream","signal"));
  document.querySelector(".streamOptions summary").prepend(art("settings","voice-video"));
  by("openPicker").classList.add("alo-hover");by("picker").addEventListener("toggle",()=>{if(by("picker").open)AloMotion.play(by("emoji"),"pop");});
  document.addEventListener("toggle",e=>{if(e.target instanceof HTMLDialogElement && e.target.open)AloMotion.play(e.target,"dialog-in");},true);
  document.querySelector(".dialogArt img").src=assets.motion.idle;
}
export function messageBody(text){
  const match=/^:(emoji|stickers)\/([a-z-]+):$/.exec(text);
  if(match && Object.hasOwn(assets[match[1]],match[2])){
    const img=art(match[1],match[2],match[2]);img.className="chat-"+match[1];return img;
  }
  const p=document.createElement("p");p.textContent=text;return p;
}

// Returns asset ID, not a security or MIME validation result.
const categories = {image:'png jpg jpeg webp gif svg bmp heic avif',video:'mp4 mov mkv webm avi m4v',audio:'mp3 wav ogg flac aac m4a opus',pdf:'pdf',document:'doc docx odt rtf',archive:'zip rar 7z tar gz bz2 xz',code:'js ts jsx tsx py cs kt java cpp c h html css json xml yaml yml sh rs go sql',spreadsheet:'xls xlsx ods csv tsv',presentation:'ppt pptx odp',app:'exe msi apk appimage dmg',font:'ttf otf woff woff2',design:'fig psd ai sketch xd',database:'db sqlite sqlite3 mdb',text:'txt md log ini'};
export function aloFileType(filename = '', mime = '') {
 const ext=filename.toLowerCase().split('.').pop();
 if(ext==='url'||ext==='webloc') return 'link';
 for(const [type,extensions] of Object.entries(categories)) if(extensions.split(' ').includes(ext)) return type;
 for(const type of ['image','video','audio']) if(mime.startsWith(type+'/')) return type;
 if(mime==='application/pdf')return 'pdf';
 return 'unknown';
}
export function setupFriends(api,dial,attachment,uploadFile){
  const dialog=by("friendsDialog");let reply=null,peer=null,cycle=0,listKey="",historyKey="";
  function action(fn){return async()=>{try{by("contactsError").textContent="";await fn();}catch(e){by("contactsError").textContent=e.message;}};}
  function button(label,fn){const b=document.createElement("button");b.textContent=label;b.onclick=action(fn);return b;}
  async function refresh(){
    const at=++cycle;
    const {people}=await api("contacts");
    if(!dialog.open || at!==cycle)return;
    const filter=by("friendFilter").value;
    const visible=people.filter(p=>(!filter||p.status===filter) && p.name.toLocaleLowerCase().includes(by("findFriend").value.toLocaleLowerCase()));
    const key=JSON.stringify(visible);
    if(key!==listKey){
      listKey=key;by("contactsList").replaceChildren();
      for(const p of visible){
        const row=document.createElement("div"),name=document.createElement("strong");name.textContent=p.name;row.append(name);
        if(p.status==="friend")row.append(button("Позвонить",()=>dial(p.id)));
        if(p.status==="friend")row.append(button("Написать",async()=>{if(peer!==p.id){clearReply();by("directText").value="";by("directHistory").replaceChildren();historyKey="";}peer=p.id;await refresh();by("directText").focus();}));
        if(p.status==="new"||p.status==="received")row.append(button(p.status==="received"?"Принять":"Добавить",async()=>{await api("friend",{peer:p.id});await refresh();}));
        if(p.status!=="new")row.append(button(({friend:"Убрать из друзей",received:"Отклонить",sent:"Отменить заявку"})[p.status],async()=>{await api("unfriend",{peer:p.id});await refresh();}));
        by("contactsList").append(row);
      }
      if(!visible.length)by("contactsList").textContent="Здесь появятся участники общих серверов.";
    }
    const selected=people.find(p=>p.id===peer && p.status==="friend");by("directPane").hidden=!selected;
    if(!selected){peer=null;return;}
    by("directTitle").textContent=selected.name;
    const result=await api("direct",{peer});
    if(!dialog.open || at!==cycle)return;
    const next=JSON.stringify(result.messages);
    if(next!==historyKey){
      historyKey=next;const h=by("directHistory");h.replaceChildren();
      for(const m of result.messages){
        const line=document.createElement("section"),name=document.createElement("strong");name.textContent=m.name+" ";line.append(name);
        if(m.quote){const quote=document.createElement("blockquote");quote.textContent=m.quote;line.append(quote);}
        line.append(m.filename?attachment(m,peer):messageBody(m.body));
        line.append(button("Ответить",()=>{reply=m.id;by("directReply").hidden=false;by("directReply").querySelector("span").textContent=m.body.slice(0,100);by("directText").focus();}),
          button("♥ "+m.likes,async()=>{await api("direct_react",{mid:m.id,peer,on:!m.liked});cue("reaction");await refresh();}));
        h.append(line);
      }
      h.scrollTop=h.scrollHeight;
    }
  }
  by("contacts").onclick=action(async()=>{dialog.showModal();await refresh();});
  by("closeFriends").onclick=()=>dialog.close();
  function clearReply(){reply=null;by("directReply").hidden=true;}
  by("clearDirectReply").onclick=clearReply;
  by("directFile").onchange=action(async()=>{const f=by("directFile").files[0],target=peer;by("directFile").value="";if(target){await uploadFile(f,target);await refresh();}});
  by("friendFilter").onchange=action(refresh);
  by("findFriend").oninput=action(refresh);
  by("directForm").onsubmit=e=>{e.preventDefault();const field=by("directText"),text=field.value,target=peer;if(!target||!text.trim())return;
    const submit=e.submitter;submit.disabled=true;
    action(async()=>{try{await api("direct_send",{peer:target,text,reply});if(peer===target && field.value===text){field.value="";clearReply();}await refresh();}finally{submit.disabled=false;}})();};
  let timer;dialog.addEventListener("toggle",()=>{clearInterval(timer);if(dialog.open)timer=setInterval(action(refresh),2500);});
}

export function decorate(node,avatar,frame){
  const hasAvatar=Object.hasOwn(assets.avatars,avatar||"");
  background(node,"avatars",hasAvatar?avatar:"");node.classList.toggle("decorated",hasAvatar);
  node.classList.add("portrait");node.style.setProperty("--frame",Object.hasOwn(assets.frames,frame||"")?'url("'+assets.frames[frame]+'")':"none");
}

export function alertDesktop(type){
  if(localStorage.aloNotify!=="on" || document.hasFocus())return;
  if(window.chrome?.webview)window.chrome.webview.postMessage("notify:"+type);
  else if(window.Notification?.permission==="granted")new Notification("Alo",{body:type==="call"?"Входящий звонок":"Новое сообщение",tag:"alo-"+type,icon:"icon.png"});
}
