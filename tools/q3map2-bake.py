#!/usr/bin/env python3
"""Bake a trusted source .map in isolation or compare the controlled lighting fixtures."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def box(lo, hi):
    lines = ['{']
    for axis in range(3):
        for high in (False, True):
            base = list(lo)
            if high:
                base[axis] = hi[axis]
            a, b = base.copy(), base.copy()
            a[(axis + 1) % 3] += 64
            b[(axis + 2) % 3] += 64
            points = [base, b, a] if high else [base, a, b]
            lines.append(' '.join('( %d %d %d )' % tuple(p) for p in points)
                         + ' vx/matte 0 0 0 1 1 0 0 0')
    return '\n'.join(lines + ['}'])


def room(name):
    walls = [box((-144, -144, -16), (144, 144, 0)), box((-144, -144, 192), (144, 144, 208)),
             box((-144, -144, 0), (-128, 144, 192)), box((128, -144, 0), (144, 144, 192)),
             box((-128, -144, 0), (128, -128, 192)), box((-128, 128, 0), (128, 144, 192))]
    if name in ('occluded', 'bounce'):
        walls.append(box((-8, -64, 0), (8, 64, 136)))
    light = {'classname': 'light', 'origin': '-64 0 96', 'light': '120'}
    entities = [{'classname': 'info_player_deathmatch', 'origin': '64 0 32'}, light]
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


def bake(args, src, output, bounce):
    with tempfile.TemporaryDirectory() as tmp:
        base = Path(tmp)
        maps = base / 'data/maps'
        maps.mkdir(parents=True)
        target = maps / src.name
        shutil.copyfile(src, target)
        if args.check:
            # Constant opaque 50% grey TGA for reproducible radiosity.
            tex = base / 'data/textures/vx/matte.tga'
            tex.parent.mkdir(parents=True)
            tex.write_bytes(bytes([0, 0, 2] + [0] * 9 + [16, 0, 16, 0, 24, 0]) + bytes([128] * 768))
        common = ['-game', 'xonotic', '-fs_basepath', str(base), '-fs_nohomepath',
                  '-fs_nomagicpath', '-threads', '1']
        if args.base:
            common.extend(['-fs_basepath', str(args.base.resolve())])
        for stage in [['-bsp', '-meta', '-samplesize', str(args.spacing)], ['-vis'],
                      ['-light', '-deluxe', '-patchshadows', '-bounce', str(bounce)]]:
            cmd = [str(args.compiler.resolve()), *stage[:1], *common, *stage[1:], str(target)]
            run = subprocess.run(cmd, cwd=base, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            if run.returncode or b'**** leaked ****' in run.stdout.lower():
                raise RuntimeError(run.stdout.decode(errors='replace')[-3000:])
        vx = 'vx.cmd' if os.name == 'nt' else 'vx'
        result = subprocess.check_output([str(ROOT / vx), 'light', str(src.resolve()), str(output.resolve()),
                                          f'q3map2 {args.spacing}', '--compiled', str(target.with_suffix('.bsp'))],
                                         cwd=ROOT, text=True)
        data = json.loads(result.splitlines()[-1])
        print(json.dumps(data), flush=True)
        return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('compiler', type=Path)
    parser.add_argument('source', type=Path, nargs='?')
    parser.add_argument('output', type=Path, nargs='?')
    parser.add_argument('--check', action='store_true')
    parser.add_argument('--base', type=Path, help='game root containing data/ with shaders and textures')
    parser.add_argument('--spacing', type=int, default=8, choices=range(4, 129), metavar='4..128')
    parser.add_argument('--bounce', type=int, default=2, choices=range(9))
    args = parser.parse_args()
    print('q3map2 SHA-256', hashlib.sha256(args.compiler.read_bytes()).hexdigest(), flush=True)
    if not args.check:
        if not args.source or args.source.suffix != '.map' or not args.output:
            parser.error('expected source.map output.vmap')
        bake(args, args.source, args.output, args.bounce)
        return
    if args.base or args.spacing != 8:
        parser.error('controlled fixtures require isolated assets and spacing 8')
    with tempfile.TemporaryDirectory() as tmp:
        # Limits are in 8-bit sRGB levels, over every matching RGB channel.
        # Keep the independent solver honest as well as checking reprojection.
        limits = {'point': (0.01, 1), 'color': (0.01, 1), 'spot': (0.06, 14),
                  'occluded': (0.25, 100), 'bounce': (15.0, 110)}
        for name, (mean, peak) in limits.items():
            src = Path(tmp) / (name + '.map')
            src.write_text(room(name))
            data = bake(args, src, src.with_suffix('.vmap'), 2 if name == 'bounce' else 0)
            stats = data['comparison']
            if stats['nativeMAE'] > mean or stats['nativeMax'] > peak:
                raise RuntimeError(f'{name} exceeded native deviation limits')
            expected = 6302 if name in ('occluded', 'bounce') else 5478
            if (data['compiledLuxels'] != expected or stats['samples'] != 3 * expected
                    or stats['storedMax'] > 1 or stats['storedMAE'] > 0.13):
                raise RuntimeError('Insufficient coverage or excessive atlas error')


if __name__ == '__main__':
    main()
