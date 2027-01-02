const Godot = async (moduleConfig) => {
    // Needed for working [JSImport]/[JSExport] and multithreading
    // It actually kind of worked with only single thread, but
    // [JSImport]/[JSExport] still didn't work.
    delete moduleConfig['instantiateWasm'];

    // Depends on "dotnet.native.wasm" being in place of "godot.wasm".
    const nativeWasmPath = moduleConfig['locateFile']("godot.wasm");

    // Dynamic module import.
    const dotnetjs = await import('./_framework/dotnet.js');
    const dotnet = dotnetjs.dotnet;

    dotnet
        // Pass emscripten config.
        .withModuleConfig(moduleConfig)
        .withConfig({
            // We passed -sPTHREAD_POOL_SIZE=0 as C# depend on it, but C# provides its own
            // setting to configure the initial thread pool size that we can use instead.
            pthreadPoolInitialSize: (moduleConfig['emscriptenPoolSize'] || 8) + 1,
            threadPoolUnusedSize: 2,
            // Enables sync calls from and to [JSImport]/[JSExport]
            // when multithreading is enabled.
            jsThreadBlockingMode: 'ThrowWhenBlockingWait',
        })
        .withResourceLoader((_type, name, _defaultUri, _integrity, _behavior) => {
            if (name === "dotnet.native.wasm" || (name.startsWith("dotnet.native") && name.endsWith(".wasm"))) {
                // if (preloadedWasm) {
                //     // Resource loader allows us to pass a promise with response
                //     // so we pass preloaded wasm here as a promise.
                //     const promise = Promise.resolve(preloadedWasm);
                //     preloadedWasm = null;
                //     return promise;
                // }
                // // Now that we don't have wasm, if it needs it for something
                // // pass the path to it.
                return nativeWasmPath;
            }
            // Use the default path.
            return null;
        });

    await dotnet.download();
    const { setModuleImports, getAssemblyExports, getConfig, runMain, Module } = await dotnet.create();

    const dotnetConfig = getConfig();

    setModuleImports("main.js", {
        Sample: {
            Test: {
                add: (a, b) => a + b,
                delay: (ms) => new Promise(resolve => setTimeout(resolve, ms)),
            }
        }
    });
    const exports = await getAssemblyExports(dotnetConfig.mainAssemblyName);
    await runMain();

    // Use custom [JSExport] as main, as it can be blocking.
    Module.callMain = exports.LibGodot.Entry.WebMain;
    return Module;
};
