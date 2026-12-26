#!/usr/bin/env python3
"""Bake a trusted source .map in isolation or compare the controlled lighting fixtures."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import struct
import zipfile
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def box(lo, hi, *, slope=0):
    lines = ['{']
    for axis in range(3):
        for high in (False, True):
            base = list(lo)
            if high:
                base[axis] = hi[axis]
            a, b = base.copy(), base.copy()
            a[(axis + 1) % 3] += 64
            b[(axis + 2) % 3] += 64
            if axis == 2 and high:
                a[2] += slope
            points = [base, b, a] if high else [base, a, b]
            lines.append(' '.join('( %d %d %d )' % tuple(p) for p in points)
                         + ' vx/matte 0 0 0 1 1 0 0 0')
    return '\n'.join(lines + ['}'])


def room(name):
    walls = [box((-144, -144, -16), (144, 144, 0)), box((-144, -144, 192), (144, 144, 208)),
             box((-144, -144, 0), (-128, 144, 192)), box((128, -144, 0), (144, 144, 192)),
             box((-128, -144, 0), (128, -128, 192)), box((-128, 128, 0), (128, 144, 192))]
    if name == 'wide':
        walls = [w.replace('vx/matte 0 0 0 1 1', 'vx/matte 32 16 0 1 1') for w in walls]
    if name in ('occluded', 'bounce'):
        walls.append(box((-8, -64, 0), (8, 64, 136)))
    if name == 'primitive':
        # An oblique top plane and asymmetric texture matrix. Reconstructing
        # these from a normalized plane can perturb both vertices and lighting.
        walls.append(box((-40, -40, 0), (40, 40, 64), slope=31))
        projection = '( ( 0.028125 -0.003 0.375 ) ( 0.00625 0.03125 -0.225 ) ) vx/matte'
        walls = ['{\nbrushDef\n' + w.replace('vx/matte 0 0 0 1 1', projection) + '\n}' for w in walls]
    if name == 'curve':
        # A curved, lightmapped patch with asymmetric UVs and a non-default model grid.
        walls.append('''{
patchDef2
{
vx/matte
( 3 3 0 0 0 )
(
( ( -56 64 12 0 0 ) ( -56 0 12 0 0.5 ) ( -56 -64 12 0 1 ) )
( ( 0 64 84 0.5 0 ) ( 0 0 84 0.5 0.5 ) ( 0 -64 84 0.5 1 ) )
( ( 56 64 12 1 0 ) ( 56 0 12 1 0.5 ) ( 56 -64 12 1 1 ) )
)
}
}''')
        walls.insert(0, '"gridsize" "32 32 48"')
    light = {'classname': 'light', 'origin': '-64 0 96', 'light': '120'}
    entities = [{'classname': 'info_player_deathmatch', 'origin': '64 0 32'}, light]
    if name == 'emitter':
        # No point light. Only the ceiling shader can light the room.
        walls[1] = walls[1].replace('vx/matte', 'vx/panel')
        entities.remove(light)
    if name == 'color':
        light.update(_color='0.27 0.55 0.8', _anglescale='0.72')
        entities.append(dict(classname='light', origin='80 48 64', light='80', _color='1 0.25 0.1'))
    if name == 'spot':
        light.update(target='aim', radius='76')
        entities.append(dict(classname='target_position', targetname='aim', origin='0 0 0'))
    lines = ['{', '"classname" "worldspawn"', *walls, '}']
    for entity in entities:
        lines.extend(['{', *(f'"{k}" "{v}"' for k, v in entity.items()), '}'])
    return '\n'.join(lines) + '\n'


def vx(*args):
    runner = ROOT / ('vx.cmd' if os.name == 'nt' else 'vx')
    return subprocess.check_output([str(runner), 'light', *map(str, args)], cwd=ROOT, text=True)


def compile_map(args, src, output, count, assets=None):
    opts = ['--base', assets.resolve()] if assets else []
    return json.loads(vx(src.resolve(), output.resolve(), f'q3map2 {args.spacing}',
                         '--compiler', args.compiler.resolve(), '--bounce', count, *opts).splitlines()[-1])


def lump(bsp, i):
    start, length = struct.unpack_from('<ii', bsp, 8 + i * 8)
    if bsp[:4] != b'IBSP' or min(start, length) < 0 or start + length > len(bsp):
        raise ValueError('Invalid BSP directory')
    return bsp[start:start + length]


def vertex_lighting(bsp):
    data = lump(bsp, 10)
    return b''.join(data[i+20:i+28] + data[i+40:i+44] for i in range(0, len(data), 44))


def compare(name, reference, output, external=None):
    # Reference reader is independent of BspReader. Compare EVERY compiled byte
    # in the lighting-bearing lumps as well as the renderer's de-interleaved data.
    with tempfile.TemporaryDirectory() as tmp:
        saved = Path(tmp) / 'saved'
        vx('--extract', output, saved)
        actual = (saved / 'world.bsp').read_bytes()

        def equal(label, ref, encoded):
            if ref != encoded:
                raise RuntimeError(f'{name} {label}: {len(ref)} vs {len(encoded)} bytes, '
                                   f'{sum(a != b for a,b in zip(ref, encoded))} differences in common range')

        for i in range(17):
            equal('lump ' + str(i), lump(reference, i), lump(actual, i))
        # This compiler records the lighting flags but omits the temporary
        # filesystem paths. Also gate on the header, directory and padding.
        equal('complete BSP', reference, actual)
        if external is not None:
            equal('external pages', external, (saved / 'pages.rgb').read_bytes())
        rgb = external if external is not None else lump(reference, 14)
        grid = lump(reference, 15)
        vertices = lump(reference, 10)
        uv_colors = vertex_lighting(reference)
        if not rgb or not grid or not vertices or len(vertices) % 44 or len(rgb) % 6:
            raise RuntimeError(f'{name} empty or malformed reference')
        equal('decoded light and direction pages', rgb, (saved / 'decoded.rgb').read_bytes())
        equal('decoded vertex UV and colour', uv_colors, (saved / 'vertices.bin').read_bytes())
        equal('decoded light grid', grid, (saved / 'grid.bin').read_bytes())
        print(json.dumps(dict(scene=name, source='release' if external is not None else 'fresh q3map2',
                              faces=len(lump(reference, 13)) // 104, vertices=len(vertices) // 44,
                              rgbBytes=len(rgb), gridBytes=len(grid), comparedLumps=17, differentBytes=0,
                              bspBytes=len(reference), referenceBspSha256=hashlib.sha256(reference).hexdigest(),
                              savedBspSha256=hashlib.sha256(actual).hexdigest(),
                              pageSha256=hashlib.sha256(rgb).hexdigest())), flush=True)


def check_room(args, name, root):
    # Independent invocation. The vx bake has a separate directory and a separate
    # compilation of the source. Neither bake reads the other's BSP.
    base = root / 'reference'
    (base / 'data/maps').mkdir(parents=True)
    tex = base / 'data/textures/vx/matte.tga'
    tex.parent.mkdir(parents=True)
    w, h = (128, 32) if name == 'wide' else (16, 16)
    tex.write_bytes(bytes([0, 0, 2] + [0] * 9 + [w, 0, h, 0, 24, 0]) + bytes([128] * (3 * w * h)))
    if name == 'emitter':
        scripts = base / 'data/scripts'
        scripts.mkdir()
        (scripts / 'shaderlist.txt').write_text('fixture\n')
        tex.with_name('panel.tga').write_bytes(tex.read_bytes())
        (scripts / 'fixture.shader').write_text("""textures/vx/panel
{
    q3map_surfacelight 400
    q3map_lightsubdivide 64
    {
        map textures/vx/panel.tga
    }
}
""")
    target = base / 'data/maps' / (name + '.map')
    src = root / target.name
    src.write_text(room(name))
    target.write_bytes(src.read_bytes())
    count = 2 if name == 'bounce' else 0
    output = root / (name + '.vmap')
    compile_map(args, src, output, count, base)
    reference = reference_compile(args, base, target, count)
    if not any(lump(reference, 14)[:128 * 128 * 3]):
        raise RuntimeError(f'{name} has a black reference lightmap')
    if name == 'curve':
        faces = lump(reference, 13)
        if not any(struct.unpack_from('<i', faces, i+8)[0] == 2 for i in range(0, len(faces), 104)):
            raise RuntimeError('Compiler lost the test patch')
    compare(name, reference, output)
    if name == 'wide':
        # Lower just the ceiling. Edit the canonical plane distance in the
        # saved document, and move the same plane in the independent .map.
        lines = output.read_text().splitlines(keepends=True)
        indices = [i for i, line in enumerate(lines) if line.startswith('f ')]
        if len(indices) != 36 or any(not lines[i].endswith(' 128 32\n') for i in indices):
            raise RuntimeError('Classic face dimensions were not persisted')
        index = indices[10]
        fields = lines[index].split()
        if list(map(float, fields[1:5])) != [0, 0, -1, -192]:
            raise RuntimeError('Unexpected ceiling plane')
        fields[4] = '-184'
        lines[index] = ' '.join(fields) + '\n'
        output.write_text(''.join(lines))
        rebaked = root / 'lowered.vmap'
        compile_map(args, output, rebaked, count, base)
        direct = target.with_name('lowered.map')
        original = src.read_text().splitlines(keepends=True)
        plane = [i for i, line in enumerate(original) if line.startswith('( ')][10]
        original[plane] = original[plane].replace(' 192 )', ' 184 )')
        direct.write_text(''.join(original))
        direct_edit = reference_compile(args, base, direct, count)
        if lump(direct_edit, 14) == lump(reference, 14):
            raise RuntimeError('Moving the ceiling kept stale lightmaps')
        compare('wide-lowered', direct_edit, rebaked)
    if name in ('point', 'curve', 'primitive'):
        text = output.read_text()
        changed = text.replace('"light" "120"', '"light" "260"')
        if text == changed:
            raise RuntimeError('Light edit was not applied')
        output.write_text(changed)
        rejected = subprocess.run([str(ROOT / ('vx.cmd' if os.name == 'nt' else 'vx')), 'light',
                                   '--extract', str(output), str(root / 'stale')], cwd=ROOT, capture_output=True)
        if not rejected.returncode or b'validation' not in rejected.stdout + rejected.stderr:
            raise RuntimeError('Stale bake was not rejected for its document hash')
        rebaked = root / 'edited.vmap'
        compile_map(args, output, rebaked, count, base)
        exported = target.with_name('edited.map')
        vx('--export-map', output, exported)
        edited = reference_compile(args, base, exported, count)
        if lump(edited, 14) == lump(reference, 14):
            raise RuntimeError('Edited light kept stale pages')
        if len(lump(edited, 13)) != len(lump(reference, 13)):
            raise RuntimeError('Re-export changed face count')
        # Also edit the original map independently. A bug in the brush
        # exporter must not pass just because both compilers saw the same mistake.
        direct = target.with_name('direct.map')
        direct.write_text(src.read_text().replace('"light" "120"', '"light" "260"'))
        direct_edit = reference_compile(args, base, direct, count)
        if direct_edit != edited:
            changed = [i for i in range(17) if lump(direct_edit, i) != lump(edited, i)]
            raise RuntimeError(f'{name} changed compiler data on source round trip (changed lumps {changed})')
        compare(name + '-edited', edited, rebaked)


def reference_compile(args, base, target, count):
    for stage in [['-bsp', '-meta', '-samplesize', '8'], ['-vis'],
                  ['-light', '-deluxe', '-patchshadows', '-bounce', str(count)]]:
        cmd = [str(args.compiler.resolve()), stage[0], '-game', 'xonotic', '-fs_basepath', str(base),
               '-fs_nohomepath', '-fs_nomagicpath', '-threads', '1', *stage[1:], str(target)]
        run = subprocess.run(cmd, cwd=base, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        if run.returncode or b'**** leaked ****' in run.stdout.lower():
            raise RuntimeError(run.stdout.decode(errors='replace')[-3000:])
    return target.with_suffix('.bsp').read_bytes()


def check_pack(name, root):
    pack = ROOT / 'data/maps' / (name + '.pk3')
    digest = json.loads((ROOT / 'data/maps.lock.json').read_text())['packs'][name]['sha256']
    if hashlib.sha256(pack.read_bytes()).hexdigest() != digest:
        raise RuntimeError(f'{name} pack hash mismatch')
    with zipfile.ZipFile(pack) as archive:
        bsp = root / (name + '.bsp')
        bsp.write_bytes(archive.read('maps/' + bsp.name))
        names = sorted(p for p in archive.namelist() if p.startswith(f'maps/{name}/lm_') and p.endswith('.png'))
        if not names or names != [f'maps/{name}/lm_{i:04d}.png' for i in range(len(names))]:
            raise RuntimeError('Non-contiguous external lightmaps')
        images = []
        for filename in names:
            path = root / Path(filename).name
            path.write_bytes(archive.read(filename))
            images.append(path)
    rgb = root / 'pages.rgb'
    subprocess.run(['convert', *images, '-depth', '8', 'rgb:' + str(rgb)], check=True)
    out = root / (name + '.vmap')
    vx(bsp, out, 'q3map2', '--deluxe-rgb', rgb)
    compare(name, bsp.read_bytes(), out, rgb.read_bytes())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('compiler', type=Path)
    parser.add_argument('source', type=Path, nargs='?')
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('--check', action='store_true')
    parser.add_argument('--check-packs', action='store_true')
    parser.add_argument('--base', type=Path, help='game root containing data/ with shaders and textures')
    parser.add_argument('--spacing', type=int, default=8, choices=range(4, 129), metavar='4..128')
    parser.add_argument('--bounce', type=int, default=2, choices=range(9))
    args = parser.parse_args()
    print(json.dumps(dict(compilerSha256=hashlib.sha256(args.compiler.read_bytes()).hexdigest())), flush=True)
    if not (args.check or args.check_packs):
        if not args.source or not args.output:
            parser.error('expected source.map or source.vmap and a separate output.vmap')
        print(json.dumps(compile_map(args, args.source, args.output, args.bounce, args.base)))
        return
    if args.base or args.spacing != 8 or args.source or args.output:
        parser.error('controlled fixtures require isolated assets and spacing 8')
    if args.check:
        for name in ('wide', 'point', 'color', 'spot', 'occluded', 'bounce', 'curve', 'primitive', 'emitter'):
            with tempfile.TemporaryDirectory() as tmp:
                check_room(args, name, Path(tmp))
    if args.check_packs:
        for name in ('runningman', 'fuse', 'finalrage', 'catharsis'):
            with tempfile.TemporaryDirectory() as tmp:
                check_pack(name, Path(tmp))


if __name__ == '__main__':
    main()
