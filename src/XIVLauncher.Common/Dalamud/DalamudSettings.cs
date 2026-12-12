using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;
using XIVLauncher.Common.Util;

namespace XIVLauncher.Common.Dalamud
{
    public class DalamudSettings
    {
        public string? DalamudBetaKey { get; set; } = null;
        public bool DoDalamudRuntime { get; set; } = false;
        public string DalamudBetaKind { get; set; }

        public static string GetConfigPath(DirectoryInfo configFolder) => Path.Combine(configFolder.FullName, "dalamudConfig.json");

        public static DalamudSettings GetSettings(DirectoryInfo configFolder)
        {
            var configPath = GetConfigPath(configFolder);
            DalamudSettings deserialized = null;

            try
            {
                if (File.Exists(configPath))
                {
                    var config = JObject.Parse(File.ReadAllText(configPath));
                    var repo = (string?)config["MainRepoUrl"];
                    const string legacyRepo = "raw.githubusercontent.com/Dalamud-DailyRoutines/PluginDistD17/main/pluginmaster.json";
                    if (repo == null ||
                        string.Equals(repo, "https://gh.atmoomen.top/" + legacyRepo, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(repo, "https://gh.atmoomen.top/https://" + legacyRepo, StringComparison.OrdinalIgnoreCase))
                    {
                        config["MainRepoUrl"] = ServerAddress.SoilPluginMasterUrl;
                        var backupPath = configPath + ".before-plugin-domain-migration";
                        if (!File.Exists(backupPath))
                            File.Copy(configPath, backupPath);

                        var tempPath = configPath + ".plugin-domain-migration.tmp";
                        File.Copy(configPath, tempPath, true);
                        File.WriteAllText(tempPath, config.ToString(Formatting.Indented));
                        File.Move(tempPath, configPath, true);
                        Log.Information("[DUPDATE] Migrated plugin main repository to {Url}", ServerAddress.SoilPluginMasterUrl);
                    }

                    deserialized = config.ToObject<DalamudSettings>();
                }
                else
                {
                    File.WriteAllText(configPath, new JObject
                    {
                        ["MainRepoUrl"] = ServerAddress.SoilPluginMasterUrl,
                    }.ToString(Formatting.Indented));
                    deserialized = new DalamudSettings();
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Couldn't deserialize Dalamud settings");
            }

            deserialized ??= new DalamudSettings(); // In case the .json is corrupted
            return deserialized;
        }
    }
}
