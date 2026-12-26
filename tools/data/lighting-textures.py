#!/usr/bin/env python3
"""Stage the two cross-pack materials for a scoped Fuse and Runningman install.

A full vx maps install already provides these. Only copy texture entries from
the pinned dependencies. Never install an extra level or replace a source pack.
"""
import argparse
import hashlib
import json
from pathlib import Path
import zipfile

ROOT = Path(__file__).resolve().parents[2]
SOURCES = {
    'glowplant': ['map_glowplant/biolumi2_blue' + suffix for suffix in ('', '_qei', '_li')],
    'space-elevator': ['map_space-elevator/hangwires'],
}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('packs', type=Path, help='Directory containing the two original locked dependency packs')
    parser.add_argument('output', type=Path, help='New .pk3 file for the scoped install')
    args = parser.parse_args()
    if args.output.suffix != '.pk3':
        parser.error('expected a new .pk3 path')
    lock = json.loads((ROOT / 'data/maps.lock.json').read_text())['packs']
    entries = {}
    for source, names in SOURCES.items():
        pack = args.packs / (source + '.pk3')
        with pack.open('rb') as stream:
            if hashlib.sha256(stream.read()).hexdigest() != lock[source]['sha256']:
                raise ValueError(f'Pack hash mismatch for {source}')
            with zipfile.ZipFile(stream) as archive:
                for name in names:
                    path = 'dds/textures/' + name + '.dds'
                    entries[path] = archive.read(path)
    with zipfile.ZipFile(args.output, 'x') as out:
        for name, data in entries.items():
            out.writestr(zipfile.ZipInfo(name), data, compress_type=zipfile.ZIP_DEFLATED)
            print(hashlib.sha256(data).hexdigest(), name)


if __name__ == '__main__':
    main()
