#!/usr/bin/env python3
"""Check render-thread choices without running a game or writing to a developer's override.cfg."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def main():
    settings = (ROOT / "project.godot").read_text(encoding="utf-8").splitlines()
    assert "driver/threads/thread_model=2" in settings
    assert "driver/threads/thread_model.linux=1" in settings
    with tempfile.TemporaryDirectory(prefix="vx render choice ") as folder:
        root = Path(folder)
        shutil.copy2(ROOT / "tools/vx/Commands/RenderThread.cs", root)
        (root / "probe.csproj").write_text("""
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>""")
        (root / "Program.cs").write_text("""
using Vx.Commands;
static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Unexpected render-thread selection.");
}
Directory.CreateDirectory("Linux");
Directory.CreateDirectory("Windows");
File.WriteAllText("Linux/client", "");
File.WriteAllText("Windows/client", "");
var initial = RenderThread.Sites();
Check(initial.Count == 3 && !initial[1].Separate && initial[2].Separate);
Check(!initial.Any(s => s.NonDefault));
Check(RenderThread.LaunchMode(["--render-thread", "safe"]) == "safe");
Check(RenderThread.LaunchMode(["--render-thread", "separate", "--host", "fuse"]) == "separate");
Check(RenderThread.LaunchMode(["--render-thread", "--host", "fuse"]) == null);

const string local = "Linux/override.cfg";
File.WriteAllLines(local, ["; >>> vx: managed block — ./vx build --render-thread removes it",
    "[rendering]", "driver/threads/thread_model=1", "; <<< vx"]);
Check(RenderThread.Apply(true) == 0);
Check(RenderThread.Sites().All(s => s.Separate));
Check(File.ReadAllLines(local).Contains("driver/threads/thread_model.linux=2"));
Check(!File.Exists("Windows/override.cfg"));
string first = File.ReadAllText(local);
Check(RenderThread.Apply(true) == 0 && File.ReadAllText(local) == first);
if (OperatingSystem.IsLinux())
{
    File.Delete(local);
    RenderThread.Sync();
    Check(File.ReadAllText(local) == first);
}
Check(RenderThread.Apply(false) == 0);
Check(RenderThread.Sites().All(s => !s.Separate));
Check(File.ReadAllLines("Windows/override.cfg").Contains("driver/threads/thread_model=1"));
const string custom = "[rendering]\\ndriver/threads/thread_model.linux=2\\n";
File.WriteAllText(local, custom);
Check(RenderThread.Apply(false) != 0 && File.ReadAllText(local) == custom);
Console.WriteLine("Render-thread selection checks passed");

namespace Vx.Commands
{
    static class Env { public static string RepoRoot => Directory.GetCurrentDirectory(); }
    static class Wrappers
    {
        public static (string, string)[] AllPresets =>
            [("linux-client", "Linux/client"), ("windows-client", "Windows/client")];
    }
}
""", encoding="utf-8")
        subprocess.run(["dotnet", "run", "--project", "probe.csproj"], check=True, cwd=root,
                       env={**os.environ, "DOTNET_ROLL_FORWARD": "LatestMajor"})


if __name__ == "__main__":
    main()
