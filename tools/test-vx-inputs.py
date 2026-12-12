#!/usr/bin/env python3
"""Exercise the native vx launcher against a disposable SDK project graph."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def main():
    with tempfile.TemporaryDirectory(prefix="vx dependencies ") as temp:
        root = Path(temp)
        launcher = "vx.cmd" if os.name == "nt" else "vx"
        shutil.copy2(ROOT / launcher, root)
        (root / "tools/lib").mkdir(parents=True)
        (root / "project.godot").touch()
        (root / "Directory.Build.props").write_text(
            "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework>"
            "<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>"
            "<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>")
        for name, ref in [("tools/vx", "src/Decor"), ("src/Decor", "src/Common"), ("src/Common", "")]:
            project = root / name
            project.mkdir(parents=True)
            link = ""
            if ref:
                target = (ref + "/" + Path(ref).name + ".csproj").replace("/", "\\")
                link = f'<ItemGroup><ProjectReference Include="..\\..\\{target}" /></ItemGroup>'
            output = "<PropertyGroup><OutputType>Exe</OutputType><AssemblyName>vx</AssemblyName></PropertyGroup>" if name == "tools/vx" else ""
            filename = "Vx" if name == "tools/vx" else project.name
            (project / (filename + ".csproj")).write_text(f'<Project Sdk="Microsoft.NET.Sdk">{output}{link}</Project>')
        shutil.copy2(ROOT / "tools/vx/RunnerInputs.cs", root / "tools/vx")
        (root / "tools/vx/Program.cs").write_text('''
if (args.Length == 2) return Vx.RunnerInputs.Check(args[1], args[0] == "--record-runner-inputs");
Console.WriteLine(Layer.Value);
return 0;''')
        dep = root / "src/Decor/Layer.cs"
        leaf = root / "src/Common/Leaf.cs"
        dep.write_text('public static class Layer { public static string Value => Leaf.Value; }')
        leaf.write_text('public static class Leaf { public static string Value => "one"; }')

        def run(expected, rebuild):
            p = subprocess.run([str(root / launcher)], cwd=root, capture_output=True, text=True)
            assert p.returncode == 0 and p.stdout.strip() == expected, (p.stdout, p.stderr)
            assert ("building the task runner" in p.stderr) == rebuild, p.stderr

        run("one", True)
        run("one", False)
        leaf.write_text(leaf.read_text().replace("one", "two"))
        run("two", True)
        run("two", False)
        dep.write_text(dep.read_text().replace("Leaf.Value", 'Leaf.Value + "!"'))
        run("two!", True)
        run("two!", False)
        addition = root / "src/Common/Added.cs"
        addition.write_text("// Add a source")
        run("two!", True)
        addition.unlink()
        run("two!", True)
        (root / "src/Decor/obj/Ignored.cs").touch()
        run("two!", False)
        print(launcher, "passed first run, unchanged runs, transitive and direct edits, addition, removal and obj exclusion")


if __name__ == "__main__":
    main()
