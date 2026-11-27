using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace ShiftConvert
{
    internal sealed class ConversionHistoryItem
    {
        public string SourceName { get; set; }
        public string TargetFormat { get; set; }
        public string OutputPath { get; set; }
        public string Timestamp { get; set; }
        public bool Ok { get; set; }
        public string Message { get; set; }

        public override string ToString()
        {
            return string.Format("[{0}] {1} {2} -> {3}  ({4})",
                Timestamp ?? "",
                Ok ? "OK" : "ERR",
                SourceName ?? "",
                TargetFormat ?? "",
                Message ?? "");
        }
    }

    internal sealed class AppSettings
    {
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppRegName = "ShiftConvert";

        public bool SaveInConvertedSubfolder { get; set; }
        public bool RevealInExplorerAfterConvert { get; set; }
        public bool EnableHoverTrigger { get; set; }
        public bool EnableDragTrigger { get; set; }

        public AppSettings()
        {
            SaveInConvertedSubfolder = false;
            RevealInExplorerAfterConvert = false;
            EnableHoverTrigger = true;
            EnableDragTrigger = true;
        }

        public static string GetSettingsPath(string baseDir)
        {
            return Path.Combine(baseDir, "settings.json");
        }

        public static AppSettings Load(string baseDir)
        {
            string path = GetSettingsPath(baseDir);
            if (!File.Exists(path)) return new AppSettings();
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                AppSettings s = ser.Deserialize<AppSettings>(File.ReadAllText(path));
                return s ?? new AppSettings();
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save(string baseDir)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                File.WriteAllText(GetSettingsPath(baseDir), ser.Serialize(this));
            }
            catch { }
        }

        public static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AppRegName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetStartupEnabled(bool enable, string exePath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(AppRegName, "\"" + exePath + "\" --tray");
                    }
                    else
                    {
                        if (key.GetValue(AppRegName) != null) key.DeleteValue(AppRegName, false);
                    }
                }
            }
            catch { }
        }
    }
}
