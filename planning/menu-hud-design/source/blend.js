// Shared parts for the four round-two themes: branding fonts, tabs, segment cells, tables.
import {I,W,WEP,MODES,SV,CTF,DM,TM,FEED,FEEDC,xh,kd} from './kit.js';
export * from './kit.js';
export const TABS=['Home','Multiplayer','Singleplayer','Media','Settings'],MTABS=['Match','Multiplayer','Media','Settings'];
export const tabs=(on,l=TABS)=>`<nav class="tabs">${l.map(t=>`<span class="${t==on?'on':''}">${t}</span>`).join('')}</nav>`;
export const brand=(h=52,w=196)=>`<span class="brand row"><img src="img/vortex-emblem.svg" style="width:${h}px;height:${h}px"><img src="img/vortex-wordmark.svg" style="width:${w}px"></span>`;
export const keys=a=>a.map(([k,t])=>`<span class="kh"><span class="key"${k=='~'?' style="font-family:Inter"':''}>${k}</span>${t}</span>`).join('');
// Vortexal's 1 is narrow, so live numbers sit in fixed-width digit boxes and never jump sideways.
export const dg=(n,st='')=>`<span class="dg" style="${st}">${[...String(n)].map(c=>/\d/.test(c)?`<i>${c}</i>`:`<i class="p">${c}</i>`).join('')}</span>`;
export const HP=v=>v<=25?'var(--orange)':v<=50?'var(--amber)':'var(--frost)';
export const frac=(v,i,per)=>Math.max(0,Math.min(1,(v-i*per)/per));
// one segment; f is how full it is. Empty segments keep an outline so the missing part can be counted too.
export const cell=(f,w,h,c,x='')=>`<span class="ce" style="width:${w}px;height:${h}px;${x}"><i style="width:${(f*100).toFixed(1)}%;background:${c}"></i></span>`;
export const seg=({v,from=0,n=10,per=10,w,h,gap=4,c,x='',rev=0})=>`<span class="seg" style="gap:${gap}px;${rev?'flex-direction:row-reverse':''}">${[...Array(n).keys()].map(i=>cell(frac(v,from+i,per),w,h,c,(rev?'transform:scaleX(-1);':'')+x)).join('')}</span>`;
export const own=['blaster','shotgun','machinegun','mortar','electro','crylink','vortex','hagar','devastator'];
export const pc=p=>p<60?'':p<150?'color:var(--amber)':'color:var(--bad)';
export const short=m=>({ctf:'Capture',tdm:'Team DM',dm:'DM',ft:'Freeze Tag',ca:'Clan Arena',dom:'Domination'})[m]||MODES[m];
export const feed=(f,t)=>f.map(r=>`<div class="fr ${r[0]=='Kestrel'||r[2]=='Kestrel'?'mine':''}">${t?TM(r[3],13):''}<span>${r[0]}</span>${W(r[1],44,26)}${t?TM(r[4],13):''}<span>${r[2]}</span></div>`).join('');
export const SET=[['Resolution','o','1920 x 1080'],['Window','o','Full screen'],['Vertical sync','o','Off'],['Frame rate limit','o','240'],['Resolution scaling','s','100%',80],['Brightness','s','1.15',62],['Contrast','s','1.00',50],['Gamma','s','1.10',56],['Saturation','s','1.00',50],['Texture filtering','o','16x'],['Show frames per second','t',1]];
export const CATS=['Video','Effects','Audio','Game','Input','User','Misc'];
const chev=d=>`<svg width="11" height="18" viewBox="0 0 11 18" class="chev"><path d="${d<0?'M9 1 2 9l7 8':'M2 1l7 8-7 8'}" fill="none" stroke="currentColor" stroke-width="2.4"/></svg>`;
export const ctl=([,k,t,p])=>k=='o'?`<span class="v">${chev(-1)}<span>${t}</span>${chev(1)}</span>`:k=='s'?`<span class="v"><span class="trk">${[...Array(20).keys()].map(i=>`<i class="${i<p/5?'f':''}"></i>`).join('')}</span><span class="tv">${t}</span></span>`:`<span class="v e"><span class="sw"><b class="${t?'':'on'}">Off</b><b class="${t?'on':''}">On</b></span></span>`;
export const COLS=[['Ping',p=>`<span style="${pc(p.ping)}">${p.ping}</span>`],['Loss',p=>p.pl?p.pl+'%':'0'],['Kills',p=>p.k],['Deaths',p=>p.d],['Suicides',p=>p.su],['Team K',p=>p.tk],['Damage',p=>p.dmg],['Taken',p=>p.tkn],['Pickups',p=>p.pu],['FC kills',p=>p.fck],['Returns',p=>p.ret],['Caps',p=>p.cap],['Score',p=>p.sc]];
// two tables side by side: short labels and a width per column, so neighbours never touch
export const WCOLS=COLS.map((c,i)=>[['Ping','Loss','Kills','Deaths','Self','TK','Damage','Taken','Pickups','FC kills','Returns','Caps','Score'][i],c[1],'w'+[46,46,46,60,44,36,70,60,68,68,68,48,60][i]]);
export const byPing=[...SV].sort((a,b)=>a.ping-b.ping);
export const FCOLS=[...COLS.slice(0,5),['K/D',p=>kd(p)],...COLS.slice(6,8),COLS[12]];
export const carry=(p,t,s=22)=>p.carry?I(t=='R'?'flag_blue_taken':'flag_red_taken',s,s,`color:var(--${t=='R'?'blu':'red'})`):'';
export const table=(L,cols,t,rank=0)=>`<table class="tb"><tr><th class="n">Player</th>${cols.map(c=>`<th class="${c[2]||''}">${c[0]}</th>`).join('')}</tr>${L.map((p,i)=>`<tr class="${p.me?'me':''}"><td class="n"><span class="row" style="gap:10px">${rank?`<span class="rk">${rank+i}</span>`:''}${p.n}${carry(p,t)}</span></td>${cols.map((c,j)=>`<td class="${j==cols.length-1?'tsc':''}">${c[1](p)}</td>`).join('')}</tr>`).join('')}</table>`;
export const acc=(a,w=30,st='')=>`<div class="acc" style="${st}">${own.map(o=>`<span>${W(o,w,w*.76)}<b>${a[o]}%</b></span>`).join('')}</div>`;
export const items=(m)=>`<span class="row its">${[['item_mega_health','Mega'],['item_large_armor','Big armor'],['strength','Strength'],['shield','Shield']].map(([i,k])=>`<span class="row" style="gap:9px">${I(i,24)}<b>${m[k]}</b>${k}</span>`).join('')}</span>`;
export const radar=(s=220)=>`<div class="radar" style="width:${s}px;height:${s}px"><div style="position:absolute;inset:-24px;background:url(maps/runningmanctf_mini.jpg) center/cover;mix-blend-mode:screen;opacity:.6;filter:grayscale(1) contrast(1.4)"></div><svg width="${s}" height="${s}" viewBox="0 0 230 230" style="position:absolute;inset:0"><path d="M115 94 125 125 115 117 105 125Z" fill="#fff"/><path d="M60 76l9 9-9 9-9-9z" fill="#ff6a61"/><path d="M82 148l9 9-9 9-9-9z" fill="#ff6a61"/><circle cx="170" cy="60" r="8" fill="#55adff"/></svg></div>`;
export const clearXh=xh();
export const VALS=[[100,0],[86,62],[50,100],[34,12],[8,0],[168,140]];
