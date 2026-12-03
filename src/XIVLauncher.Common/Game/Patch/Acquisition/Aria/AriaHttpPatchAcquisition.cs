using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AriaNet;
using Serilog;
using XIVLauncher.Common.Util;

namespace XIVLauncher.Common.Game.Patch.Acquisition.Aria
{
    public class AriaHttpPatchAcquisition : PatchAcquisition
    {
        private static Process ariaProcess;
        private static AriaManager manager;
        private static long maxDownloadSpeed;

        private readonly object downloadLock = new();
        private AriaManager? downloadManager;
        private string? downloadId;
        private volatile bool cancelled;

        public static async Task InitializeAsync(long maxDownloadSpeed, FileInfo logFile)
        {
            AriaHttpPatchAcquisition.maxDownloadSpeed = maxDownloadSpeed;

            if (ariaProcess == null || ariaProcess.HasExited)
            {
                // Kill stray aria2c-xl processes
                var stray = Process.GetProcessesByName("aria2c-xl");

                foreach (var process in stray)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "[ARIA] Could not kill stray process.");
                    }
                }

                // I don't really see the point of this, but aria complains if we don't provide a secret
                var rng = new Random();
                var secret = BitConverter.ToString(MD5.Create().ComputeHash(Encoding.UTF8.GetBytes($"{rng.Next()}{rng.Next()}{rng.Next()}{rng.Next()}")));

                var ariaPath = Path.Combine(Paths.ResourcesPath, "aria2c-xl.exe");
                var ariaPrefixArgs = string.Empty;

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    ariaPath = "aria2c";

                    if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    {
                        const string armAriaPath = "/opt/homebrew/bin/aria2c";
                        const string intelAriaPath = "/usr/local/bin/aria2c";

                        if (File.Exists(armAriaPath))
                        {
                            ariaPath = armAriaPath;
                        }
                        else if (File.Exists(intelAriaPath))
                        {
                            if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
                            {
                                ariaPath = "/usr/bin/arch";
                                ariaPrefixArgs = $"-x86_64 {intelAriaPath} ";
                            }
                            else
                            {
                                ariaPath = intelAriaPath;
                            }
                        }
                        else
                        {
                            throw new FileNotFoundException("aria2c was not found. Install it with Homebrew (`brew install aria2`).");
                        }
                    }
                }

                var ariaPort = PlatformHelpers.GetAvailablePort();
                var ariaHost = $"http://localhost:{ariaPort}/jsonrpc";

                var ariaArgs =
                    $"--enable-rpc --rpc-secret={secret} --rpc-listen-port={ariaPort} --log=\"{logFile.FullName}\" --log-level=notice --max-connection-per-server=8 --auto-file-renaming=false --allow-overwrite=true";

                Log.Verbose($"[ARIA] Aria process not there, creating from {ariaPath} {ariaPrefixArgs}{ariaArgs}...");

                var startInfo = new ProcessStartInfo(ariaPath, ariaPrefixArgs + ariaArgs)
                {
#if !DEBUG
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
#endif
                    UseShellExecute = false,
                };

                ariaProcess = Process.Start(startInfo);

                Thread.Sleep(400);

                if (ariaProcess == null)
                    throw new Exception("ariaProcess was null.");

                if (ariaProcess.HasExited)
                    throw new Exception("ariaProcess has exited.");

                manager = new AriaManager(secret, ariaHost);
            }
        }

        public static async Task UnInitializeAsync()
        {
            if (ariaProcess is {HasExited: false})
            {
                try
                {
                    await manager.Shutdown().WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // ignored
                }

                Thread.Sleep(1000);

                if (!ariaProcess.HasExited)
                    ariaProcess.Kill();
            }
        }

        public override async Task StartDownloadAsync(string url, FileInfo outFile)
        {
            if (this.cancelled)
                return;

            var client = manager;
            await client.AddUri(new List<string>()
            {
                url
            }, new Dictionary<string, string>()
            {
                {"user-agent", Constants.PatcherUserAgent},
                {"out", outFile.Name},
                {"dir", outFile.Directory.FullName},
                {"max-connection-per-server", "8"},
                {"max-tries", "100"},
                {"max-download-limit", maxDownloadSpeed.ToString()},
                {"auto-file-renaming", "false"},
                {"allow-overwrite", "true"},
            }).ContinueWith(t =>
            {
                if (t.IsFaulted || t.IsCanceled)
                {
                    if (this.cancelled)
                        return;

                    Log.Error(t.Exception, $"[ARIA] Could not send download RPC for {url}");
                    OnComplete(AcquisitionResult.Error);
                    return;
                }

                var gid = t.Result;
                bool cancelledBeforeRegistration;
                lock (this.downloadLock)
                {
                    cancelledBeforeRegistration = this.cancelled;
                    if (!cancelledBeforeRegistration)
                    {
                        this.downloadManager = client;
                        this.downloadId = gid;
                    }
                }

                if (cancelledBeforeRegistration)
                {
                    _ = PauseDownloadAsync(client, gid);
                    return;
                }

                Log.Verbose($"[ARIA] GID# {gid} for {url}");

                _ = Task.Run(async () =>
                {
                    while (!this.cancelled)
                    {
                        try
                        {
                            var status = await client.GetStatus(gid);
                            if (this.cancelled)
                                return;

                            if (status.Status == "complete")
                            {
                                Log.Verbose($"[ARIA] GID# {gid} for {url} SUCCESS");

                                OnComplete(AcquisitionResult.Success);
                                return;
                            }

                            if (status.Status == "removed")
                            {
                                Log.Verbose($"[ARIA] GID# {gid} for {url} CANCEL");

                                OnComplete(AcquisitionResult.Cancelled);
                                return;
                            }

                            if (status.Status == "error")
                            {
                                Log.Verbose($"[ARIA] GID# {gid} for {url} FAULTED");

                                OnComplete(AcquisitionResult.Error);
                                return;
                            }

                            OnProgressChanged(new AcquisitionProgress
                            {
                                BytesPerSecondSpeed = long.Parse(status.DownloadSpeed),
                                Progress = long.Parse(status.CompletedLength),
                            });
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, $"[ARIA] Failed to get status for GID# {gid} ({url})");
                        }

                        await Task.Delay(500);
                    }
                });
            });
        }

        public override async Task CancelAsync()
        {
            AriaManager? client;
            string? gid;
            lock (this.downloadLock)
            {
                this.cancelled = true;
                client = this.downloadManager;
                gid = this.downloadId;
            }

            if (client != null && gid != null)
                await PauseDownloadAsync(client, gid);
        }

        private static async Task PauseDownloadAsync(AriaManager client, string gid)
        {
            try
            {
                await client.PauseTask(gid);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[ARIA] Could not pause GID {Gid}", gid);
            }
        }
    }
}
