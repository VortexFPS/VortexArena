#!/usr/bin/env python3
"""Join a successful vx decorate --audit-maps --solve audit to Godot cycle captures."""

import argparse
from base64 import b64decode, b64encode
import json
from pathlib import Path
import re


def image(path):
    data = path.read_bytes()
    if not data.startswith(b"\x89PNG\r\n\x1a\n") or data[-8:-4] != b"IEND":
        raise ValueError(f"Incomplete PNG at {path}")
    return "data:image/png;base64," + b64encode(data).decode("ascii"), data[16:24]


def collect(audit, folder, require_survey=False, retakes=False):
    report = json.loads(audit.read_text(encoding="utf-8"))
    if report["schema"] != 1 or report["errors"] or not report["maps"]:
        raise ValueError("Expected a successful, nonempty schema 1 audit")
    shots = json.loads((folder / "decor-cycle.json").read_text(encoding="utf-8"))
    maps = report["maps"]
    if len(shots) != len(maps) or len({m["name"] for m in maps}) != len(maps):
        raise ValueError("The audit and the cycle must cover the same maps once each")
    captures = {s["name"]: s for s in shots}
    if retakes:
        partial = json.loads((folder / "decor-cycle-partial.json").read_text(encoding="utf-8"))
        replacements = {s["name"]: s for s in partial}
        if not partial or len(partial) != len(replacements) or not replacements.keys() <= captures.keys():
            raise ValueError("Retakes must name distinct maps from the original cycle")
        for name, shot in replacements.items():
            if any(shot[k] != captures[name][k] for k in ("theme", "variant", "spawn", "seed")):
                raise ValueError(f"Different recipe or spawn for retake of {name}")
        captures.update(replacements)
    for row in maps:
        name, solution = row["name"], row["solution"]
        if not solution or row["issues"]:
            raise ValueError(f"Need a successful --solve result for {name}")
        shot = captures.get(name, {})
        expected = dict(theme=solution["theme"], pieces=solution["pieces"], faces=row["faces"], seed=47)
        if any(shot.get(k) != v for k, v in expected.items()):
            raise ValueError(f"Render and audit disagree on {name}. Repeat both with the same packs.")
        if not all(re.fullmatch(r"[\w-]+", s) for s in (name, shot["theme"])):
            raise ValueError(f"Invalid capture name for {name}")
        row["spawn"], row["variant"] = shot["spawn"], shot["variant"]
        row["labels"], size = image(folder / f"cycle-{name}-labels.png")
        row["render"], other = image(folder / f"cycle-{name}-{shot['theme']}.png")
        if size != other:
            raise ValueError(f"Mismatched capture sizes for {name}")
        if (require_survey or shot.get("views")) and (not shot.get("views") or shot["views"] != solution.get("views")):
            raise ValueError(f"Camera manifest and audit disagree on {name}. Repeat the survey with the same build.")
        row["views"] = {}
        for view in shot.get("views", []):
            kind = view["kind"]
            if kind not in ("door", "passage", "stairs", "corner", "room") or kind in row["views"]:
                raise ValueError(f"Invalid or duplicate viewpoint on {name}")
            view["render"], other = image(folder / f"cycle-{name}-{shot['theme']}-{kind}.png")
            if size != other or len(view["eye"]) != 3 or len(view["target"]) != 3:
                raise ValueError(f"Mismatched viewpoint for {name} {kind}")
            row["views"][kind] = view
    return maps


def compare_previous(maps, baseline):
    """Include only images at the same resolution, spawn, recipe and camera."""
    records = json.loads((baseline / "decor-cycle.json").read_text(encoding="utf-8"))
    old = {s["name"]: s for s in records}
    if len(records) != len(old):
        raise ValueError("Duplicate map in baseline cycle")
    for row in maps:
        name = row["name"]
        prior = old.get(name)
        if not prior:
            continue
        expected = dict(theme=row["solution"]["theme"], faces=row["faces"], seed=47,
                        variant=row["variant"], spawn=row["spawn"])
        if any(prior.get(k) != v for k, v in expected.items()):
            raise ValueError(f"Different baseline recipe or spawn for {name}")
        prefix = baseline / f"cycle-{name}-{prior['theme']}"
        current_size = b64decode(row["render"].split(",", 1)[1][:32])[16:24]

        def add(target, path):
            target["previous"], size = image(path)
            if size != current_size:
                raise ValueError(f"Different baseline resolution at {path}")

        add(row, Path(f"{prefix}.png"))
        for camera in prior.get("views", []):
            kind = camera["kind"]
            now = row["views"].get(kind)
            if now and now["eye"] == camera["eye"] and now["target"] == camera["target"]:
                add(now, Path(f"{prefix}-{kind}.png"))


# Embed the captures for an offline, portable report. Only text nodes receive map data.
PAGE = """<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Vortex Arena · Decoration review</title>
<style>
*{box-sizing:border-box}body{margin:0;background:#0e131b;color:#eff5f9;font:15px/1.5 system-ui,sans-serif}
main{margin:auto;max-width:1190px;padding:clamp(14px,3vw,36px)}p{color:#a6b7cd;margin:.55rem 0}
h1,h2{margin:0;line-height:1.26;letter-spacing:-.035em}h1{font-size:clamp(27px,4vw,42px)}h2{font-size:23px}
header{margin-bottom:23px}small{letter-spacing:.15em;color:#7ee4c6;font-weight:700}
.row{display:flex;gap:10px;align-items:center;flex-wrap:wrap;margin:12px 0}
select,button{padding:10px 13px;background:#1b2636;border:1px solid #34455c;color:inherit;border-radius:6px;font:inherit}
button{cursor:pointer}button:disabled{background:#195650;color:#e8fff8;cursor:default}button:hover,button:focus,select:focus{background:#254056}select{flex:1;min-width:140px}
input{accent-color:#7ee4c6;flex:1;min-width:60px;cursor:ew-resize}
#viewer{position:relative;background:#080c13;border-radius:9px;overflow:hidden;--pos:25%}
img{display:block;width:100%}#labels{position:absolute;inset:0;clip-path:inset(0 calc(100% - var(--pos)) 0 0)}
#line{position:absolute;inset:0 auto 0 var(--pos);width:1px;background:white}
#legend{gap:6px 16px;color:#c8d3e1;font-size:13px;margin-bottom:24px}
#legend span:before{content:"";display:inline-block;width:10px;height:10px;border-radius:3px;background:var(--color);margin-right:6px}
#stats{display:grid;grid-template-columns:repeat(auto-fit,minmax(125px,1fr));gap:1px;background:#2b3747;
border:1px solid #2b3747;border-radius:9px;overflow:hidden;margin:18px 0}
#stats p{font-size:13px;padding:11px 13px;margin:0;background:#151e2b}strong{display:block;font-size:20px;color:white}
details{background:#151e2b;border-radius:7px;padding:10px 14px;margin:8px 0}summary{cursor:pointer}
details p{overflow-wrap:anywhere}#count{color:#7ee4c6;font-variant-numeric:tabular-nums}
</style>
<main>
<header><small>VORTEX ARENA &nbsp; / &nbsp; MAP EDITOR</small>
<h1>Decoration review</h1><p id="total"></p></header>
<div class="row"><button id="back" aria-label="Previous map">←</button>
<select id="pick" aria-label="Map and theme"></select><button id="next" aria-label="Next map">→</button><span id="count"></span></div>
<div class="row" id="views"></div><div id="viewer"><img id="render" alt="Decorated import"><img id="labels" alt="Compiled map geometry by role"><div id="line"></div></div>
<div class="row" id="overlay"><select id="layer" aria-label="Compare with"><option value="previous">Earlier art pass</option><option value="labels">Geometry</option></select><button id="showLabels">Geometry</button>
<input id="wipe" type="range" min="0" max="100" value="25" aria-label="Comparison image percentage">
<button id="showRender">Themed</button></div>
<div class="row" id="legend"></div>
<h2 id="heading"></h2><p id="recipe"></p><div id="stats"></div>
<section id="breakdown"></section>
<p>Drag to compare the same camera. The geometry view is available at spawn.
When an earlier capture matches the camera, the slider can compare the two art passes.
Sky, invisible triggers, collision clips and no-draw surfaces are hidden in the geometry view.
The audit counts all source faces. Room boundaries and architectural features are inferred.
Door views require a traversable threshold, both jambs and a lintel. Open passages have a clear route
without enough support for a frame. Blocked openings failed the standing route check at the sample point.
An absent view means the search found no supported angle for that category.</p>
</main>
<script id="data" type="application/json">__MAPS__</script>
<script>
const maps=JSON.parse(document.getElementById('data').textContent);
const el=id=>document.getElementById(id), num=n=>n.toLocaleString('en-US');
const sum=key=>num(maps.reduce((a,m)=>a+m[key],0));
const pick=el('pick'), wipe=el('wipe');
el('total').textContent=[maps.length+' maps',new Set(maps.map(m=>m.solution.theme)).size+' themes',
    sum('faces')+' faces',num(maps.reduce((n,m)=>n+1+Object.keys(m.views).length,0))+' cameras','Seed 47'].join('   ·   ');
for(const [role,color] of Object.entries({Floor:'48c69b',Wall:'598bbe',Ceiling:'596081',Slope:'ffc559',
    Patch:'b684ef',Mesh:'f38a5a',Glass:'9cdcf9','Inline model':'ff4455',Other:'d6ea51'})){
    const chip=document.createElement('span');chip.textContent=role;chip.style.setProperty('--color','#'+color);el('legend').append(chip);
}
maps.forEach((m,i)=>pick.add(new Option(m.name+'   /   '+m.solution.theme.replaceAll('_',' '),i)));
let preferred='previous';
function show(i){
    pick.selectedIndex=(i+maps.length)%maps.length;
    const m=maps[pick.selectedIndex], s=m.solution;
    el('count').textContent=(pick.selectedIndex+1)+' / '+maps.length;
    el('render').src=m.render;el('labels').src=m.labels;
    el('heading').textContent=m.name+'   /   '+s.theme.replaceAll('_',' ')+'   ·   '+m.variant;
    el('recipe').textContent='Spawn '+m.spawn+'   ·   '+m.cell+' unit grid   ·   '+s.fairness;
    const spawn=el('recipe').textContent;
    el('views').replaceChildren();
    function view(key) {
        const v=m.views[key];
        el('render').src=v?v.render:m.render;
        const prior=(v||m).previous, select=el('layer'), compare=!!prior||!v;
        el('overlay').style.display=compare?'flex':'none';
        el('labels').style.display=compare?'block':'none';
        el('line').style.display=compare?'block':'none';
        select.style.display=prior&&!v?'block':'none';
        function layer(key){
            select.value=key;
            el('labels').src=key==='previous'?prior:m.labels;
            el('labels').alt=key==='previous'?'Earlier art pass':'Compiled map geometry by role';
            el('showLabels').textContent=key==='previous'?'Earlier':'Geometry';
            el('legend').style.display=!v&&key==='labels'?'flex':'none';
        }
        layer(prior?(v?'previous':preferred):'labels');
        select.onchange=()=>{preferred=select.value;layer(preferred)};
        el('recipe').textContent=v?v.source+'   ·   Camera ('+v.eye.map(Math.round).join(', ')+')   ·   Aim ('+v.target.map(Math.round).join(', ')+')':spawn;
        for(const b of el('views').children)b.disabled=b.value===key;
    }
    for(const [key,label] of Object.entries({spawn:'Spawn comparison',door:'Door',passage:'Open passage',stairs:'Stairs',corner:'Corner',room:'Room centre'})){
        if(key!=='spawn'&&!m.views[key])continue;
        const b=document.createElement('button');b.value=key;b.textContent=label;b.onclick=()=>view(key);el('views').append(b);
    }
    view('spawn');
    el('stats').replaceChildren();el('breakdown').replaceChildren();
    for(const [k,v] of Object.entries({Faces:m.faces,Brushes:m.brushes,Components:m.components,Rooms:m.rooms,
        'Skinned runs':s.skins,'Skin batches':s.batches,Pieces:s.pieces,'Kit triangles':s.triangles,
        'Joined wall sections':s.arcades??0,'Fitted corners':s.cornerReturns??0})){
        const p=document.createElement('p'), n=document.createElement('strong');n.textContent=num(v);p.append(n,k);el('stats').append(p);
    }
    for(const [k,counts] of Object.entries({'Face types':m.geometry,'Face roles':m.roles,'Brush volumes':m.volumes,
        'Entity classes':m.classes,'Room features':m.features,'Generated details':s.profiles,'Material sets by run':s.materials??{}})){
        const d=document.createElement('details'), label=document.createElement('summary'), p=document.createElement('p');
        label.textContent=k;p.textContent=Object.entries(counts).map(([k,v])=>k+' × '+num(v)).join('   ·   ')||'None';
        d.append(label,p);el('breakdown').append(d);
    }
}
function split(n){wipe.value=n;el('viewer').style.setProperty('--pos',n+'%');}
const viewer=el('viewer');
viewer.style.touchAction='pan-y';
viewer.style.cursor='ew-resize';
function drag(e){
    const box=viewer.getBoundingClientRect();
    split(Math.max(0,Math.min(100,(e.clientX-box.left)*100/box.width)));
}
viewer.onpointerdown=e=>{e.preventDefault();viewer.setPointerCapture(e.pointerId);drag(e)};
viewer.onpointermove=e=>{if(viewer.hasPointerCapture(e.pointerId))drag(e)};
el('showLabels').onclick=()=>split(100);el('showRender').onclick=()=>split(0);wipe.oninput=()=>split(wipe.value);
el('back').onclick=()=>show(pick.selectedIndex-1);el('next').onclick=()=>show(pick.selectedIndex+1);
pick.onchange=()=>show(pick.selectedIndex);
show(Math.max(0,maps.findIndex(m=>m.name==='glowplant')));
</script></html>"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("audit", type=Path, help="JSON summary from vx decorate --audit-maps --solve --json")
    parser.add_argument("--folder", type=Path, default=Path("screenshots"), help="Directory containing Godot cycle PNGs")
    parser.add_argument("--require-survey", action="store_true", help="Require the audited feature cameras for every map")
    parser.add_argument("--retakes", action="store_true", help="Use the latest partial cycle for re-rendered maps")
    parser.add_argument("--baseline", type=Path, help="Older cycle folder for comparisons at matching cameras")
    parser.add_argument("--maps-per-page", type=int, help="Split portable reports into numbered files for sharing")
    args = parser.parse_args()
    if args.maps_per_page is not None and args.maps_per_page < 1:
        parser.error("--maps-per-page must be positive")
    try:
        maps = collect(args.audit, args.folder, args.require_survey, args.retakes)
        if args.baseline:
            compare_previous(maps, args.baseline)
        chunk = args.maps_per_page or len(maps)
        for i in range(0, len(maps), chunk):
            page = maps[i:i+chunk]
            suffix = f"-{i//chunk + 1}" if args.maps_per_page else ""
            output = args.folder / f"decoration-review{suffix}.html"
            data = json.dumps(page, allow_nan=False, separators=(",", ":")).replace("<", r"\u003c")
            output.write_text(PAGE.replace("__MAPS__", data), encoding="utf-8")
            print(f"Saved {len(page)} comparisons in {output}")
    except (OSError, ValueError, KeyError, TypeError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
