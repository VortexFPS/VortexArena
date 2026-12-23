#!/usr/bin/env python3
"""Combine the pinned LibGodot bridge and Godot shell without downloading Wasm twice."""

import argparse
from pathlib import Path


def replace_once(source: str, before: str, after: str) -> str:
    if source.count(before) != 1:
        raise ValueError(f"unexpected pinned browser shell text: {before!r}")
    return source.replace(before, after, 1)


def combine(bridge: str, shell: str) -> str:
    bridge = replace_once(
        bridge,
        "delete moduleConfig['instantiateWasm'];",
        """delete moduleConfig['instantiateWasm'];
    let preloadedWasm = moduleConfig['libgodotWasmResponse'];
    delete moduleConfig['libgodotWasmResponse'];""",
    )
    # .NET accepts a Promise<Response> from the resource loader. Give it the response
    # Godot already fetched, including its body stream, instead of fetching the URL again.
    bridge = replace_once(
        bridge,
        "\n                return nativeWasmPath;",
        """
                if (preloadedWasm) {
                    const response = preloadedWasm;
                    preloadedWasm = null;
                    return Promise.resolve(response);
                }
                return nativeWasmPath;""",
    )
    shell = replace_once(
        shell,
        """const cloned = new Response(response.clone().body, { 'headers': [['content-type', 'application/wasm']] });
							Godot(me.config.getModuleConfig(loadPath, cloned)).then(function (module) {""",
        """const config = me.config.getModuleConfig(loadPath, null);
							config['libgodotWasmResponse'] = response;
							Godot(config).then(function (module) {""",
    )
    return bridge + "\n" + shell


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bridge", type=Path, help="published GodotBrigde.js")
    parser.add_argument("shell", type=Path, help="godot.js from the pinned Godot web shell ZIP")
    parser.add_argument("output", type=Path, help="combined browser script, normally index.js")
    args = parser.parse_args()
    args.output.write_text(combine(args.bridge.read_text(), args.shell.read_text()), encoding="utf-8")


if __name__ == "__main__":
    main()
