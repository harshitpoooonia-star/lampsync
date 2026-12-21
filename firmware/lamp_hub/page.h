// Phone / laptop control page, served at http://lamps.local. Kept in a header: Arduino's .ino preprocessor mangles it.
#pragma once
const char PAGE[] PROGMEM = R"HTML(<!doctype html>
<html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="theme-color" content="#0b0d12"><title>Lamps</title>
<style>
:root{--bg:#0b0d12;--card:#151922;--line:#242a36;--text:#e9ecf2;--dim:#8a93a6;--acc:#7aa2ff}
*{box-sizing:border-box;margin:0;-webkit-tap-highlight-color:transparent}
body{background:var(--bg);color:var(--text);font:15px/1.4 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;padding:20px 16px 40px;max-width:520px;margin:auto}
header{display:flex;align-items:center;justify-content:space-between;margin-bottom:18px}
h1{font-size:22px;font-weight:650;letter-spacing:-.01em}
.live{font-size:13px;color:var(--dim);display:flex;align-items:center;gap:6px}
.live i{width:8px;height:8px;border-radius:50%;background:#444}.live.on i{background:#3ddc84;box-shadow:0 0 8px #3ddc84}
.lamps{display:grid;grid-template-columns:1fr 1fr;gap:12px;margin-bottom:18px}
.lamp{background:var(--card);border:1px solid var(--line);border-radius:18px;padding:16px;display:flex;flex-direction:column;align-items:center;gap:12px;cursor:pointer;transition:border-color .2s}
.lamp.sel{border-color:var(--acc)}
.orb{width:68px;height:68px;border-radius:22px;background:#222;transition:background .4s,box-shadow .4s}
.lamp .name{font-weight:600}.lamp .sub{font-size:12px;color:var(--dim);margin-top:-10px}
.pw{border:1px solid var(--line);background:#1d2230;color:var(--text);border-radius:999px;padding:6px 16px;font:inherit;font-size:13px}
.pw.on{background:var(--text);color:var(--bg)}
.dots{display:flex;gap:6px}.dots b{width:22px;height:6px;border-radius:3px;background:#2b3242}.dots b.on{background:var(--text)}
h2{font-size:13px;font-weight:600;color:var(--dim);text-transform:uppercase;letter-spacing:.06em;margin:22px 0 10px}
.seg{display:flex;background:var(--card);border:1px solid var(--line);border-radius:14px;padding:4px;gap:4px;overflow-x:auto}
.seg button{flex:1;border:0;background:none;color:var(--dim);font:inherit;font-size:14px;padding:10px 8px;border-radius:10px;white-space:nowrap}
.seg button.on{background:#262d3d;color:var(--text)}
.grid{display:grid;grid-template-columns:repeat(8,1fr);gap:8px}
.grid button{aspect-ratio:1;border-radius:12px;border:2px solid transparent;cursor:pointer}
.grid button.on{border-color:var(--text)}
.row{display:flex;gap:10px;align-items:center}
input[type=range]{flex:1;accent-color:var(--acc)}
.fx{display:grid;grid-template-columns:repeat(4,1fr);gap:8px}
.fx button,.btn{background:var(--card);border:1px solid var(--line);color:var(--text);border-radius:12px;padding:11px 6px;font:inherit;font-size:14px}
.fx button.on{border-color:var(--acc)}
.hint{color:var(--dim);font-size:13px;margin-top:8px}
details{margin-top:22px;background:var(--card);border:1px solid var(--line);border-radius:14px;padding:12px 14px}
summary{cursor:pointer;color:var(--dim)}
details .row{margin-top:12px;justify-content:space-between}
#setupBox+#wifiBox{margin:0 0 18px}
.setup{background:#1b2440;border:1px solid #33437a;border-radius:14px;padding:14px;margin-bottom:16px}.setup p{color:var(--dim);font-size:13px;margin-top:4px}
.net{display:flex;justify-content:space-between;width:100%;background:none;border:0;border-bottom:1px solid var(--line);color:var(--text);font:inherit;padding:11px 2px;text-align:left}
.net span{color:var(--dim)}
form input{width:100%;background:#0f1218;border:1px solid var(--line);color:var(--text);border-radius:10px;padding:11px;font:inherit;margin-top:10px}
form .btn{width:100%;margin-top:10px;background:var(--acc);color:#0b0d12;border:0;font-weight:600}
</style></head><body>
<header><h1>Lamps</h1><div class="live" id="live"><i></i><span>Screen sync idle</span></div></header>
<div class="setup" id="setupBox" hidden><b>Connect this board to your WiFi</b><p>Pick your home network below. The lamps keep working while you do this.</p></div>
<div class="lamps" id="lamps"></div>
<h2>Mode</h2>
<div class="seg" id="modes"></div>
<div id="colourBox"><h2>Colour <span id="target" style="text-transform:none;letter-spacing:0"></span></h2><div class="grid" id="grid"></div>
<p class="hint">Tap a lamp card to colour just that lamp. Tap it again for both.</p></div>
<div id="fxBox"><h2>Built-in effect</h2><div class="fx" id="fx"></div></div>
<div id="speedBox"><h2>Speed</h2><div class="row"><input type="range" min="1" max="8" id="speed"><span id="speedV"></span></div></div>
<h2>Brightness</h2><div class="seg" id="bright"></div>
<p class="hint" id="brightHint"></p>
<details><summary>Settings</summary>
<div class="row"><span>Brightness steps on the lamp</span><select id="steps" class="btn"></select></div>
<div class="row"><span>Lamp brightness out of step?</span><button class="btn" onclick="cmd({calib:1})">Recalibrate</button></div>
</details>
<details id="wifiBox"><summary>WiFi · <span id="ssid"></span></summary>
<div id="nets"></div>
<form id="wf"><input id="wssid" placeholder="Network name" autocomplete="off"><input id="wpass" type="password" placeholder="Password" autocomplete="off"><button class="btn">Connect</button></form>
<p class="hint" id="wmsg">Only 2.4 GHz networks work with this board.</p>
</details>
<script>
const SH={4:'#ff2a2a',8:'#ff5a1f',12:'#ff8a00',16:'#ffb300',20:'#ffe600',5:'#22e04a',9:'#00f08a',13:'#00e5ff',17:'#00b0ff',21:'#2a86ff',10:'#4a63ff',6:'#2340ff',14:'#8a2cff',18:'#c13bff',22:'#ff2bc2',7:'#ffffff'};
const ORDER=[4,8,12,16,20,5,9,13,17,21,10,6,14,18,22,7];
const MODES=[['sync','Screen'],['colour','Colour'],['rainbow','Rainbow'],['party','Party'],['fx','Effects']];
const FX=[[11,'Flash'],[15,'Strobe'],[19,'Fade'],[23,'Smooth']];
let NAMES=['Left','Right'];
let S=null,sel=-1,scanned=false;
const $=id=>document.getElementById(id);
function q(o){return Object.entries(o).map(([k,v])=>k+'='+encodeURIComponent(v)).join('&')}
function lampArg(){return sel<0?'both':'ab'[sel]}
async function cmd(o){try{await fetch('/cmd?'+q(o))}catch(e){}refresh()}
function esc(t){return String(t).replace(/[&<>"']/g,c=>'&#'+c.charCodeAt(0)+';')}
function bars(r){return r>-55?'▂▄▆█':r>-67?'▂▄▆':r>-78?'▂▄':'▂'}
async function scan(){scanned=true;$('nets').innerHTML='<p class="hint">Looking for networks…</p>';
  for(let k=0;k<20;k++){let r;try{r=await (await fetch('/scan')).json()}catch(e){break}
    if(r.nets){$('nets').innerHTML=r.nets.map(n=>`<button class="net" data-s="${esc(n.ssid)}">${esc(n.ssid)}<span>${bars(n.rssi)}${n.lock?' 🔒':''}</span></button>`).join('')||'<p class="hint">No 2.4 GHz networks found.</p>';
      document.querySelectorAll('.net').forEach(b=>b.onclick=()=>{$('wssid').value=b.dataset.s;$('wpass').focus()});return}
    await new Promise(r=>setTimeout(r,700))}
  $('nets').innerHTML='<p class="hint">Couldn\'t scan. Type the network name instead.</p>'}
$('wifiBox').ontoggle=()=>{if($('wifiBox').open&&!scanned)scan()};
$('wf').onsubmit=async e=>{e.preventDefault();const ssid=$('wssid').value,m=$('wmsg');
  let r;try{r=await fetch('/wifi',{method:'POST',body:new URLSearchParams({ssid,pass:$('wpass').value})})}catch(e){m.textContent='Board not reachable.';return}
  if(!r.ok){m.textContent=await r.text();return}
  m.textContent='Connecting to '+ssid+'…';
  let silent=false;  // the board leaves this network while it tries the new one: silence = still trying
  for(let k=0;k<32;k++){await new Promise(r=>setTimeout(r,1000));let st;
    try{st=await (await fetch('/wifistatus')).json()}catch(e){silent=true;continue}
    if(st.result.startsWith('ok')){m.textContent='Connected to '+ssid+'. '+(S&&S.setup?'The board restarts now: rejoin '+ssid+' on this phone and open http://lamps.local':'Done.');return}
    if(st.result=='fail'){m.textContent='Couldn\'t connect to '+ssid+'. Check the password, and that it is a 2.4 GHz network.';return}}
  m.textContent=silent?'The board most likely joined '+ssid+'. Join '+ssid+' on this phone and open http://lamps.local':'No answer from the board.'}
function render(){
  if(!S)return;
  if(S.names)NAMES=S.names;
  $('setupBox').hidden=!S.setup;$('ssid').textContent=S.ssid||'not set';
  if(S.setup&&!$('wifiBox').open){$('setupBox').after($('wifiBox'));$('wifiBox').open=true}
  $('live').className='live'+(S.sync?' on':'');$('live').lastChild.textContent=S.sync?'Screen sync live':'Screen sync idle';
  $('lamps').innerHTML=S.lamps.map((l,i)=>{const c=SH[l.shown];const lit=l.on&&c;
    return `<div class="lamp${sel==i?' sel':''}" onclick="pick(${i})"><div class="orb" style="background:${lit?c:'#20242e'};box-shadow:${lit?'0 0 34px '+c+'88':'none'}"></div>
    <div class="name">${esc(NAMES[i])}</div><div class="sub">${l.on?'on':'off'}</div>
    <div class="dots">${Array.from({length:S.steps},(_,k)=>`<b class="${l.at>=k?'on':''}"></b>`).join('')}</div>
    <button class="pw${l.power?' on':''}" onclick="event.stopPropagation();cmd({lamp:'ab'[${i}],power:${l.power?0:1}})">${l.power?'On':'Off'}</button></div>`}).join('');
  $('modes').innerHTML=MODES.map(([m,t])=>`<button class="${S.mode==m?'on':''}" onclick="cmd({mode:'${m}'})">${t}</button>`).join('');
  $('target').textContent=sel<0?'· both lamps':'· '+NAMES[sel];
  const cur=sel<0?S.lamps[0].colour:S.lamps[sel].colour;
  $('grid').innerHTML=ORDER.map(c=>`<button style="background:${SH[c]}" class="${S.mode=='colour'&&cur==c?'on':''}" onclick="cmd({lamp:lampArg(),c:${c}})"></button>`).join('');
  $('fx').innerHTML=FX.map(([n,t])=>`<button class="${S.mode=='fx'&&S.fx==n?'on':''}" onclick="cmd({fx:${n}})">${t}</button>`).join('');
  $('speedBox').style.display=(S.mode=='rainbow'||S.mode=='party')?'':'none';
  if(document.activeElement!==$('speed'))$('speed').value=S.speed;$('speedV').textContent=S.speed+'/s';
  const lv=sel<0?S.lamps[0].level:S.lamps[sel].level;
  $('bright').innerHTML=Array.from({length:S.steps},(_,k)=>`<button class="${S.mode!='sync'&&lv==k?'on':''}" onclick="cmd({lamp:lampArg(),lvl:${k}})">${k+1}</button>`).join('');
  $('brightHint').textContent=S.mode=='sync'?'In Screen mode brightness follows your screen.':'';
  if(document.activeElement!==$('steps'))$('steps').innerHTML=[2,3,4,5,6,7,8,9,10].map(n=>`<option ${n==S.steps?'selected':''}>${n}</option>`).join('');
}
function pick(i){sel=sel==i?-1:i;render()}
$('speed').oninput=e=>{$('speedV').textContent=e.target.value+'/s'};
$('speed').onchange=e=>cmd({speed:e.target.value});
$('steps').onchange=e=>cmd({steps:e.target.value});
async function refresh(){try{S=await (await fetch('/state')).json();render()}catch(e){}}
refresh();setInterval(refresh,1500);
</script></body></html>)HTML";
