# "Handle is not initialized" errors from the C# bindings (2026-12-22)

The game sometimes logs `System.InvalidOperationException: Handle is not initialized` from Godot's own C# glue
(`ScriptManagerBridge.SetGodotObjectPtr` or `ScriptManagerBridge.SwapGCHandleForType`). It showed up while testing
the map-decoration crash fix with garbage collection forced to run very often.

**Conclusion:** it is a bookkeeping bug in Godot 4.6.3's C# module, not in the game. In the sequence reproduced here
it only prints an error: the object survives while native code uses it and is freed correctly afterwards. It is
unrelated to the crash fixed by `game/loaders/EngineCollections.cs`. The engine fix below
ships in the `vortex5` engine template, which the game pins from 2026-12-23. A game exported with an older template
still logs the error.

## What happens

A reference-counted engine object used from C# has a small C# wrapper. The engine keeps a handle to the wrapper: a
strong one while native code also uses the object, a weak one when only C# does.

1. Only C# holds the object, so the handle is weak. C# drops it and the garbage collector collects the wrapper. The
   wrapper's finalizer, which releases the object, has not run yet.
2. Native code takes a new reference to the object (for example through a weak reference or the resource cache).
   `CSharpLanguage::_instance_binding_reference_callback` tries to swap the weak handle for a strong one. The wrapper
   is gone, so it returns early, leaving the handle **empty** but still marked weak and `inited`.
3. Native code takes another reference. The handle still says "weak", so the engine tries to swap the empty handle:
   the `SwapGCHandleForType` error.
4. The finalizer runs and the object is freed. `_instance_binding_free_callback` sees `inited` and passes the empty
   handle to C#: the `SetGodotObjectPtr` error.

Frequent collections and a busy finalizer thread widen the gap between steps 1 and 4, so normal play rarely shows it.

## Reproduction

This needs only a scene with one node running the script. Holding the finalizer thread keeps the gap open, so it
fails every time. With 4.6.3 it printed the step 3 error on native uses 2 and 3, then the step 4 error, and ended
with `alive after: false`, meaning the object was freed.

```csharp
using System; using System.Runtime.CompilerServices; using System.Threading; using Godot;
class Blocker {
    public static ManualResetEventSlim Go = new(false), In = new(false);
    ~Blocker() { In.Set(); Go.Wait(); }
}
public partial class Main : Node {
    [MethodImpl(MethodImplOptions.NoInlining)] static WeakRef Make() { var g = new Gradient(); return WeakRef(g); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Block() { new Blocker(); }
    public override void _Ready() {
        Block(); GC.Collect(); Blocker.In.Wait(5000);
        var w = Make(); GC.Collect();
        var expr = new Expression(); expr.Parse("w.get_ref() != null", new[] { "w" });
        for (int i = 1; i <= 3; i++)
            GD.Print($"native use {i}: ", expr.Execute(new Godot.Collections.Array { w }));
        Blocker.Go.Set(); GC.WaitForPendingFinalizers();
        GD.Print("alive after: ", expr.Execute(new Godot.Collections.Array { w }));
        GetTree().Quit();
    }
}
```

## The engine fix

`tools/engine-patches/godot-4.6.3-csharp-released-handle.patch` makes both functions in
`modules/mono/csharp_script.cpp` skip a handle that is already released. The "reference removed" half of the second
function already had this check.

Results of the reproduction above on Windows x86_64, 2026-12-22. Every run ended normally:

| Engine | Runs | Errors for each run |
| --- | --- | --- |
| Official 4.6.3 editor | 1 | 3 |
| Editor with the previous six patches | 1 | 3 |
| Editor with this patch added | 5 | 0 |
| Release template `vortex4` | 3 | 3 |
| Release template with this patch added | 3 | 0 |
| Published release template `vortex5` (2026-12-23) | 3 | 0 |

The game itself also ran on the patched release template: 20 decoration theme changes on `atelier` with collections
forced to run often, no errors, normal exit. The same run on `vortex4` was clean too, so it shows that the patch
breaks nothing, not that it removes the error; the reproduction shows that.

The `vortex5` templates for Windows, Linux (x86_64 and ARM64) and macOS were all built with the patch, and
`engine.lock.json` pins them. Players get the fix with the next game release. The reproduction was run only on Windows.

**Still open:** the same function empties the handle and refills it without holding a lock. Another thread using the
object at that moment could see it empty. That was found by reading the code, not observed.
