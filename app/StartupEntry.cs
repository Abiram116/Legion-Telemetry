// Auto-start registration, and reading back whether Windows actually honours it.
//
// Deliberately a HKCU Run key rather than a scheduled task. Task Scheduler is the
// usual trick for launching elevated without a UAC prompt, but tasks do NOT appear
// in Task Manager's Startup tab, so the user gets no obvious switch to turn the
// thing off. (That is exactly why LibreHardwareMonitor's own "run at startup"
// option is invisible there.) This app needs no elevation — the collector reads
// PDH, NVML and the battery IOCTLs as a normal user — so a Run key costs nothing
// and puts the toggle where people look for it.
//
// The subtlety: when a user disables an entry in Task Manager, Windows does not
// delete the Run value. It writes a separate "StartupApproved" record and leaves
// the original key alone. Checking only for the Run value therefore reports
// "enabled" for something Windows is actively refusing to launch, so the state
// below is the AND of both.
using System;
using Microsoft.Win32;

namespace LegionApp
{
    internal static class StartupEntry
    {
        public const string ValueName = "LegionVitals";

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ApprovedKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        /// <summary>True only if the Run value exists AND Windows has not been told
        /// to suppress it from Task Manager.</summary>
        public static bool IsEnabled()
        {
            return HasRunValue() && IsApproved();
        }

        /// <summary>Set when the Run value exists but Task Manager has it disabled,
        /// so the UI can explain the discrepancy instead of silently disagreeing
        /// with Task Manager.</summary>
        public static bool IsBlockedByTaskManager()
        {
            return HasRunValue() && !IsApproved();
        }

        private static bool HasRunValue()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (k == null) return false;
                    return k.GetValue(ValueName) != null;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool IsApproved()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKey, false))
                {
                    if (k == null) return true; // no record at all means never disabled
                    var blob = k.GetValue(ValueName) as byte[];
                    if (blob == null || blob.Length == 0) return true;
                    // Byte 0 carries the state: even values are enabled, odd values
                    // (2 = enabled, 3 = disabled) are disabled. Windows stores a
                    // timestamp in the remaining bytes, which we do not need.
                    return (blob[0] & 0x01) == 0;
                }
            }
            catch (Exception) { return true; }
        }

        /// <summary>Register or remove the auto-start entry. Returns true on
        /// success. Launches with --tray so a boot-time start goes straight to the
        /// notification area instead of throwing a window at the user.</summary>
        public static bool Set(bool enable, string exePath)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return false;
                    if (enable)
                    {
                        k.SetValue(ValueName, "\"" + exePath + "\" --tray", RegistryValueKind.String);
                        // Re-enabling from our own UI should also clear a previous
                        // Task Manager disable, otherwise the checkbox would tick
                        // while Windows kept blocking the launch.
                        ClearApprovalOverride();
                    }
                    else
                    {
                        if (k.GetValue(ValueName) != null) k.DeleteValue(ValueName, false);
                    }
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static void ClearApprovalOverride()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                {
                    if (k == null) return;
                    if (k.GetValue(ValueName) != null) k.DeleteValue(ValueName, false);
                }
            }
            catch (Exception) { }
        }
    }
}
