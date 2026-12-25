import { dotnet } from './_framework/dotnet.js';

const isBrowser = typeof document !== 'undefined';

try {
  const { getAssemblyExports, getConfig, runMain } = await dotnet.create();
  if (isBrowser) {
    const config = getConfig();
    const exports = await getAssemblyExports(config.mainAssemblyName);
    const json = exports.VortexArena.Tools.WebSpike.PredictionWasm.WasmEntry.RunPredictionFixtureJson();
    const report = JSON.parse(json);
    globalThis.__VORTEX_PREDICTION_REPORT__ = report;
    const statusEl = document.getElementById('status');
    statusEl.className = 'ok';
    statusEl.textContent = `DONE: ${report.runtime} (${report.architecture}) combined=${report.combinedDigestHex}`;
    const lines = [
      `Runtime: ${report.runtime}`,
      `OS: ${report.osDescription} | Arch: ${report.architecture}`,
      `Combined digest: ${report.combinedDigestHex}`,
      '',
      ...report.scenarios.map(
        (s) => `${s.name.padEnd(16)} digest=${s.digestHex} ticks=${s.ticks} med=${s.medianTickUs.toFixed(1)}us p95=${s.p95TickUs.toFixed(1)}us total=${s.elapsedMs.toFixed(2)}ms`
      ),
    ];
    document.getElementById('summary').textContent = lines.join('\n');
  } else {
    await runMain();
  }
} catch (err) {
  if (isBrowser) {
    const statusEl = document.getElementById('status');
    statusEl.className = 'err';
    statusEl.textContent = `ERROR: ${err?.message || err}`;
    document.getElementById('summary').textContent = String(err?.stack || err);
  } else {
    console.error(err);
    process.exit(1);
  }
}
