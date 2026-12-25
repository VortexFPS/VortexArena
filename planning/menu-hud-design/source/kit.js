// Shared data and helpers. Everything named here exists in the game: gametypes, maps, weapons, scoreboard columns, cvars.
// Player and server names are sample data.
export const I=(n,w=24,h=w,st='')=>`<span class="i" style="--m:url(icons/${n}.png);width:${w}px;height:${h}px;${st}"></span>`;
export const bg=(f,st='')=>`<div class="bg" style="background-image:url(bg/${f}.jpg);${st}"></div>`;
export const WEP={blaster:['weaponlaser','Blaster',1],shotgun:['weaponshotgun','Shotgun',2],machinegun:['weaponuzi','MachineGun',3],mortar:['weapongrenadelauncher','Mortar',4],electro:['weaponelectro','Electro',5],crylink:['weaponcrylink','Crylink',6],vortex:['weaponnex','Vortex',7],hagar:['weaponhagar','Hagar',8],devastator:['weaponrocketlauncher','Devastator',9]};
export const AM={blaster:null,shotgun:'shells',machinegun:'bullets',mortar:'rockets',electro:'cells',crylink:'cells',vortex:'cells',hagar:'rockets',devastator:'rockets'};
export const W=(k,w,h,st)=>I(WEP[k][0],w,h,st);
export const MODES={dm:'Deathmatch',tdm:'Team Deathmatch',ctf:'Capture the Flag',duel:'Duel',ca:'Clan Arena',ft:'Freeze Tag',dom:'Domination',kh:'Key Hunt',ka:'Keepaway',lms:'Last Man Standing',ons:'Onslaught',as:'Assault',nb:'Nexball',cts:'Race CTS',rc:'Race',inv:'Invasion'};
export const P=(o)=>o;
// ctf row: name ping pl k d su tk dmg taken pickups fck ret caps score
const C=(n,ping,k,d,su,tk,dmg,tkn,pu,fck,ret,cap,sc,x={})=>({n,ping,pl:0,k,d,su,tk,dmg,tkn,pu,fck,ret,cap,sc,...x});
export const CTF={map:'Running Man',mode:'ctf',limit:'First to 5',time:'7:42',red:3,blue:2,
 R:[C('Kestrel',24,21,9,0,0,4310,2475,5,3,4,2,68,{me:1}),C('Scorcher',38,18,14,1,0,3790,3320,3,2,2,1,51,{carry:1}),C('Pegasus',31,16,12,0,0,3405,2890,2,4,5,0,47),C('Gator',62,11,15,0,1,2650,3515,1,1,3,0,29),C('Sensible',45,9,17,2,0,2215,3870,1,0,1,0,18),C('Mystery',118,6,13,0,0,1480,2945,0,1,2,0,14)],
 B:[C('Toxic',29,24,13,0,0,4880,3150,4,2,3,1,61,{carry:1}),C('Eureka',41,17,15,0,0,3620,3405,3,3,4,1,53),C('Delirium',35,14,16,1,0,3115,3610,2,1,1,0,31),C('Necrotic',54,12,14,0,0,2740,3260,1,2,2,0,28),C('Lion',77,8,13,0,0,1960,3015,1,0,2,0,17),C('Discbot',210,5,16,3,0,1105,3490,0,0,1,0,6,{pl:4})],
 spec:['Hellfire','Shadow'],acc:{vortex:47,devastator:38,electro:31,machinegun:29,mortar:26,shotgun:34,hagar:18,crylink:22,blaster:41},items:{Mega:4,'Big armor':6,Strength:2,Shield:1}};
const D=(n,ping,k,d,su,dmg,tkn,sc,x={})=>({n,ping,pl:0,k,d,su,dmg,tkn,sc,...x});
export const DM={map:'Xoylent',mode:'dm',limit:'First to 30',time:'6:18',
 L:[D('Toxic',29,17,9,0,3960,2410,17),D('Kestrel',24,15,8,0,3725,2180,15,{me:1}),D('Eureka',41,14,11,1,3310,2790,13),D('Scorcher',38,12,10,0,2985,2635,12),D('Pegasus',31,10,12,0,2540,2870,10),D('Delirium',35,9,11,1,2415,2720,8),D('Gator',62,7,12,0,1890,2905,7),D('Necrotic',54,6,13,0,1725,3060,6),D('Lion',77,4,11,1,1240,2675,3),D('Mystery',118,3,12,1,980,2830,2)],
 spec:['Hellfire','Shadow'],acc:{vortex:52,devastator:41,electro:33,machinegun:30,mortar:24,shotgun:36,hagar:19,crylink:21,blaster:44},items:{Mega:3,'Big armor':5,Strength:1,Shield:0}};
export const SV=[ // name mode map players max bots ping flags
 ['Rhein Arena #1','ctf','Running Man','runningmanctf',14,16,0,18,'EU'],['Overtime | Vortex + Electro','dm','Xoylent','xoylent',9,12,0,24,'EU'],['Sunday Duel Club','duel','Silent Siege','silentsiege',2,2,0,21,'EU'],['Copper Kettle CTF','ctf','Implosion','implosion',11,20,3,31,'EU'],['Clan Arena All Night','ca','Finalrage','finalrage',8,10,0,29,'EU'],['Low Grav Lounge','tdm','Trident','trident',7,16,2,44,'NA'],['Freeze Tag Regulars','ft','Glowplant','glowplant',10,12,0,38,'EU'],['Stock Rules Deathmatch','dm','Solarium','solarium',6,12,4,46,'EU'],['Kepler InstaGib','ctf','Geoplanetary','geoplanetary',12,16,0,52,'EU'],['Defrag Warmup CTS','cts','Afterslime','afterslime',5,24,0,57,'EU'],['Keyholders','kh','Catharsis','catharsis',6,12,0,61,'NA'],['Great Lakes TDM','tdm','Stormkeep','stormkeep',8,16,0,98,'NA'],['Newcomers Welcome','dm','Warfare','warfare',4,12,6,33,'EU'],['Domination Station','dom','Techassault','techassault',0,16,0,40,'EU'],['Nexball Sundays','nb','Nexball Arena','nexballarena',3,8,0,71,'NA'],['Southern Cross','ctf','Vorix','vorix',2,16,0,268,'OC']
].map(a=>({name:a[0],mode:a[1],map:a[2],img:a[3],pl:a[4],max:a[5],bots:a[6],ping:a[7],reg:a[8]}));
export const kd=p=>(p.k/Math.max(1,p.d)).toFixed(1);
export const pingC=p=>p<60?'var(--good)':p<150?'var(--warn)':'var(--bad)';
export const xh=(c='#fff',s=1)=>`<svg class="a" style="left:960px;top:540px" width="1" height="1"><g stroke="#000" stroke-opacity=".55" stroke-width="${4*s}"><path d="M-16 0H-6M16 0H6M0-16V-6M0 16V6"/></g><g stroke="${c}" stroke-width="${2*s}"><path d="M-15 0H-7M15 0H7M0-15V-7M0 15V7"/></g></svg>`;
export const arc=(cx,cy,r,a0,a1)=>{const t=a=>[cx+r*Math.cos(a*Math.PI/180),cy+r*Math.sin(a*Math.PI/180)];const [x0,y0]=t(a0),[x1,y1]=t(a1);return `M${x0.toFixed(2)} ${y0.toFixed(2)}A${r} ${r} 0 ${Math.abs(a1-a0)>180?1:0} ${a1>a0?1:0} ${x1.toFixed(2)} ${y1.toFixed(2)}`};
// Team marks: shape as well as colour, so teams never rely on hue alone. Red = diamond, Blue = disc.
export const TM=(t,s=14,c)=>`<svg width="${s}" height="${s}" viewBox="0 0 16 16" style="flex:none">${t=='R'?`<path d="M8 0 16 8 8 16 0 8Z" fill="${c||'var(--red)'}"/>`:`<circle cx="8" cy="8" r="7" fill="${c||'var(--blu)'}"/>`}</svg>`;
export const FEED=[['Toxic','vortex','Gator'],['Kestrel','devastator','Scorcher'],['Eureka','electro','Lion']];
export const FEEDC=[['Kestrel','vortex','Lion','R','B'],['Toxic','devastator','Gator','B','R'],['Scorcher','mortar','Necrotic','R','B']];
export const LOGO=(w)=>`<img src="img/vortex-wordmark.svg" style="width:${w}px;display:block">`;
export const EMB=(w)=>`<img src="img/vortex-emblem.svg" style="width:${w}px;height:${w}px;display:block">`;
export const range=n=>[...Array(n).keys()];
