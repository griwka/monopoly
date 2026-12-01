import {assets,themes} from "./kit-assets.js";
const by=id=>document.getElementById(id);
export function art(group,id,alt=""){
  const img=new Image();img.src=assets[group][id];img.alt=alt;return img;
}
export function cue(event){
  const level=Number(localStorage.aloCueVolume||0);
  if(!level || !assets.sounds[event])return;
  const audio=new Audio(assets.sounds[event]);audio.volume=Math.min(.25,level/100);audio.play().catch(()=>{});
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
  const volume=by("cueVolume");volume.value=localStorage.aloCueVolume||0;
  volume.onchange=()=>{localStorage.aloCueVolume=volume.value;cue("success");};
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
export function setupFriends(api){
  const dialog=by("friendsDialog");let peer=null,cycle=0,listKey="",historyKey="";
  function action(fn){return async()=>{try{by("contactsError").textContent="";await fn();}catch(e){by("contactsError").textContent=e.message;}};}
  function button(label,fn){const b=document.createElement("button");b.textContent=label;b.onclick=action(fn);return b;}
  async function refresh(){
    const at=++cycle;
    const {people}=await api("contacts");
    if(!dialog.open || at!==cycle)return;
    const visible=people.filter(p=>p.name.toLocaleLowerCase().includes(by("findFriend").value.toLocaleLowerCase()));
    const key=JSON.stringify(visible);
    if(key!==listKey){
      listKey=key;by("contactsList").replaceChildren();
      for(const p of visible){
        const row=document.createElement("div"),name=document.createElement("strong");name.textContent=p.name;row.append(name);
        if(p.status==="friend")row.append(button("Написать",async()=>{if(peer!==p.id){by("directText").value="";by("directHistory").replaceChildren();historyKey="";}peer=p.id;await refresh();by("directText").focus();}));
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
      for(const m of result.messages){const line=document.createElement("p"),name=document.createElement("strong");name.textContent=m.name+" ";line.append(name,document.createTextNode(m.body));h.append(line);}
      h.scrollTop=h.scrollHeight;
    }
  }
  by("contacts").onclick=action(async()=>{dialog.showModal();await refresh();});
  by("closeFriends").onclick=()=>dialog.close();
  by("findFriend").oninput=action(refresh);
  by("directForm").onsubmit=e=>{e.preventDefault();const field=by("directText"),text=field.value,target=peer;if(!target||!text.trim())return;
    const submit=e.submitter;submit.disabled=true;
    action(async()=>{try{await api("direct_send",{peer:target,text});if(peer===target && field.value===text)field.value="";await refresh();}finally{submit.disabled=false;}})();};
  let timer;dialog.addEventListener("toggle",()=>{clearInterval(timer);if(dialog.open)timer=setInterval(action(refresh),2500);});
}

export function decorate(node,avatar,frame){
  const hasAvatar=Object.hasOwn(assets.avatars,avatar||"");
  background(node,"avatars",hasAvatar?avatar:"");node.classList.toggle("decorated",hasAvatar);
  node.classList.add("portrait");node.style.setProperty("--frame",Object.hasOwn(assets.frames,frame||"")?'url("'+assets.frames[frame]+'")':"none");
}
