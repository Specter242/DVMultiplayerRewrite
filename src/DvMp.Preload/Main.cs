using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityModManagerNet;

namespace DvMp.Preload
{
    public static class Main
    {
        public static bool Load(UnityModManager.ModEntry entry)
        {
            TakePendingSettings(entry);
            try
            {
                var multiplayer = UnityModManager.FindMod("Multiplayer");
                var dvmp = UnityModManager.FindMod("DvMp");
                if (multiplayer != null && multiplayer.Enabled)
                {
                    entry.Logger.Log("Multiplayer is enabled: it provides MPAPI; nothing to preload");
                }
                else if (dvmp == null || !dvmp.Enabled)
                {
                    entry.Logger.Log("DvMp is not installed or not enabled; nothing to preload");
                }
                else if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "MultiplayerAPI"))
                {
                    entry.Logger.Log("a MultiplayerAPI is already loaded; DvMp decides whether to use it");
                }
                else
                {
                    var api = Assembly.LoadFrom(Path.Combine(dvmp.Path, "mpapi", "MultiplayerAPI.dll"));
                    entry.Logger.Log($"preloaded {api.GetName().Name} {api.GetName().Version} from DvMp's folder");
                }
            }
            catch (Exception e)
            {
                // DvMp loads the API itself later; only mods that look early miss it.
                entry.Logger.Warning($"preload failed (DvMp loads the API at its own load): {e.GetBaseException().Message}");
            }
            return true;
        }

        private static void TakePendingSettings(UnityModManager.ModEntry entry)
        {
            try
            {
                var dvmp = UnityModManager.FindMod("DvMp");
                var pending = dvmp != null ? Path.Combine(dvmp.Path, "SettingsPending") : null;
                if (pending == null || !Directory.Exists(pending))
                {
                    return;
                }
                foreach (var file in Directory.GetFiles(pending, "*.xml"))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    var mod = UnityModManager.FindMod(id);
                    if (mod == null || id == "DvMp" || id == entry.Info.Id)
                    {
                        entry.Logger.Log($"pending settings for {id}: no such mod here; dropped");
                    }
                    else
                    {
                        File.Copy(file, Path.Combine(mod.Path, "Settings.xml"), overwrite: true);
                        entry.Logger.Log($"settings for {id} replaced from DvMp's pending settings");
                    }
                    File.Delete(file);
                }
            }
            catch (Exception e)
            {
                entry.Logger.Warning($"pending settings not taken: {e.GetBaseException().Message}");
            }
        }
    }
}
