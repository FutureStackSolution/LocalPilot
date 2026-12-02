using LocalPilot.Settings;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LocalPilot.Services
{
    public enum HardwareExecutionTier
    {
        CloudOrHighVram,   // Parallel read-only sub-agents allowed
        MidLocal,          // Sequential LLM sub-agents (no overlapping GPU calls)
        ConstrainedLocal   // Zero-LLM deterministic Explorer/Verifier + 1 lean Coder LLM call
    }

    public sealed class HardwareSnapshot
    {
        public string GpuName { get; set; } = "Unknown";
        public long VramTotalMb { get; set; }
        public long VramFreeMb { get; set; }
        public long SystemRamTotalMb { get; set; }
        public long SystemRamAvailableMb { get; set; }
    }

    /// <summary>
    /// Detects local GPU VRAM, system RAM, backend locality (local vs. cloud), and
    /// live tok/s throughput to choose the optimal multi-agent execution strategy.
    /// </summary>
    public sealed class HardwareProfileService
    {
        public static HardwareProfileService Instance { get; } = new HardwareProfileService();

        private readonly SemaphoreSlim _probeLock = new SemaphoreSlim(1, 1);
        private HardwareSnapshot _cached;
        private DateTime _lastProbeUtc = DateTime.MinValue;

        private HardwareProfileService() { }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        public async Task<HardwareSnapshot> GetSnapshotAsync(CancellationToken ct = default)
        {
            if (_cached != null && (DateTime.UtcNow - _lastProbeUtc).TotalMinutes < 5)
                return _cached;

            await _probeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_cached != null && (DateTime.UtcNow - _lastProbeUtc).TotalMinutes < 5)
                    return _cached;

                var snap = new HardwareSnapshot();
                ReadSystemMemory(snap);
                await TryProbeNvidiaSmiAsync(snap, ct).ConfigureAwait(false);

                _cached = snap;
                _lastProbeUtc = DateTime.UtcNow;
                LocalPilotLogger.Log($"[Hardware] GPU={snap.GpuName} ({snap.VramTotalMb}MB VRAM, {snap.VramFreeMb}MB free), RAM={snap.SystemRamAvailableMb}/{snap.SystemRamTotalMb}MB", LogCategory.General);
                return snap;
            }
            finally
            {
                _probeLock.Release();
            }
        }

        public async Task<(HardwareExecutionTier Tier, string Reason)> ResolveTierAsync(string model, double? measuredTokPerSec, CancellationToken ct = default)
        {
            var profile = LlmProviderFactory.ResolveProfileForModel(model);
            var settings = LocalPilotSettings.Instance;
            LlmProviderType providerType = profile?.ProviderType ?? settings.ProviderType;
            string url = profile?.BaseUrl ?? (providerType == LlmProviderType.OpenAiCompatible ? settings.OpenAiBaseUrl : settings.OllamaBaseUrl) ?? "";

            if (providerType == LlmProviderType.OpenAiCompatible)
            {
                bool isLocalHost = url.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   url.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isLocalHost)
                {
                    return (HardwareExecutionTier.CloudOrHighVram, $"Remote/Cloud endpoint ({profile?.Name ?? "OpenAI"}) -> parallel sub-agents enabled.");
                }
            }

            if (measuredTokPerSec.HasValue)
            {
                if (measuredTokPerSec.Value < 5.0)
                    return (HardwareExecutionTier.ConstrainedLocal, $"Measured {measuredTokPerSec.Value:F1} tok/s (disk/CPU offload) -> deterministic Explorer + single-pass Coder.");
                if (measuredTokPerSec.Value >= 25.0)
                    return (HardwareExecutionTier.CloudOrHighVram, $"Measured {measuredTokPerSec.Value:F1} tok/s -> full multi-agent tier.");
                return (HardwareExecutionTier.MidLocal, $"Measured {measuredTokPerSec.Value:F1} tok/s -> sequential GPU-safe sub-agents.");
            }

            var snap = await GetSnapshotAsync(ct).ConfigureAwait(false);
            if (snap.VramTotalMb > 0 && snap.VramTotalMb <= 4608)
            {
                return (HardwareExecutionTier.ConstrainedLocal, $"{snap.GpuName} ({snap.VramTotalMb}MB VRAM) -> deterministic Explorer + lean Coder.");
            }
            if (snap.VramTotalMb >= 11500)
            {
                return (HardwareExecutionTier.CloudOrHighVram, $"{snap.GpuName} ({snap.VramTotalMb}MB VRAM) -> parallel sub-agents.");
            }
            if (snap.VramTotalMb > 4608)
            {
                return (HardwareExecutionTier.MidLocal, $"{snap.GpuName} ({snap.VramTotalMb}MB VRAM) -> sequential GPU-safe sub-agents.");
            }

            // No NVIDIA GPU detected; check system RAM conservatively
            if (snap.SystemRamAvailableMb > 0 && snap.SystemRamAvailableMb < 4096)
            {
                return (HardwareExecutionTier.ConstrainedLocal, "Low available RAM -> deterministic Explorer + lean Coder.");
            }

            return (HardwareExecutionTier.MidLocal, "Local inference -> sequential GPU-safe sub-agents.");
        }

        private static void ReadSystemMemory(HardwareSnapshot snap)
        {
            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref mem))
                {
                    snap.SystemRamTotalMb = (long)(mem.ullTotalPhys / (1024 * 1024));
                    snap.SystemRamAvailableMb = (long)(mem.ullAvailPhys / (1024 * 1024));
                }
            }
            catch { }
        }

        private static async Task TryProbeNvidiaSmiAsync(HardwareSnapshot snap, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return;
                    var readTask = proc.StandardOutput.ReadToEndAsync();
                    if (await Task.WhenAny(readTask, Task.Delay(1500, ct)).ConfigureAwait(false) != readTask)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        return;
                    }

                    string output = await readTask.ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(output)) return;

                    var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
                    var parts = firstLine.Split(',');
                    if (parts.Length >= 3)
                    {
                        snap.GpuName = parts[0].Trim();
                        if (long.TryParse(parts[1].Trim(), out long totalMb)) snap.VramTotalMb = totalMb;
                        if (long.TryParse(parts[2].Trim(), out long freeMb)) snap.VramFreeMb = freeMb;
                    }
                }
            }
            catch { }
        }
    }
}
