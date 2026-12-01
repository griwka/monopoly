/* Framework-independent helpers; no network, no dependencies. */
(function(root){'use strict';const allowed=new Set(['message-in','message-out','channel-in','pop','reaction','menu-in','dialog-in','toast-in','drawer-in','error','success','fade-in','highlight','delete']);
const active=new WeakMap();function play(el,name){if(!el||!allowed.has(name))return Promise.resolve();const cls='alo-'+name;active.get(el)?.();el.classList.remove(cls);void el.offsetWidth;el.classList.add(cls);return new Promise(resolve=>{let done=false;const finish=()=>{if(done)return;done=true;el.removeEventListener('animationend',end);clearTimeout(timer);el.classList.remove(cls);active.delete(el);resolve()};const end=e=>{if(e.target===el)finish()};el.addEventListener('animationend',end);const timer=setTimeout(finish,1400);active.set(el,finish);});}
function setToggle(el,value){el.setAttribute('aria-checked',String(Boolean(value)));return Boolean(value)}
function setProgress(el,value){const n=Math.min(100,Math.max(0,Number(value)||0));el.style.width=n+'%';const parent=el.closest('[role=progressbar]');if(parent)parent.setAttribute('aria-valuenow',String(n));return n;}
function setMotion(value){document.documentElement.dataset.aloMotion=value?'on':'off';}
root.AloMotion=Object.freeze({play,setToggle,setProgress,setMotion});})(window);
