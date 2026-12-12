using System;
using System.IO;
using System.Security.Principal;

namespace Stash
{
    internal static class StartupRegistration
    {
        internal const string TaskName = "StashClipboard";
        static string PreferencePath => Path.Combine(Paths.Data, "startup-enabled");
        static string Executable => Path.Combine(AppContext.BaseDirectory, "StashClipboard.exe");

        // Always launch through Task Scheduler so editor/app isolation cannot be inherited.
        public static void LaunchThroughTask()
        {
            dynamic service = Connect();
            dynamic folder = service.GetFolder(@"\");
            dynamic task = FindTask(folder);
            if (task == null)
            {
                Register(service, folder, true);
                task = folder.GetTask(TaskName);
            }
            bool enabled = task.Enabled;
            try
            {
                if (!enabled) task.Enabled = true;
                task.Run(null);
            }
            finally { if (!enabled) task.Enabled = false; }
        }
        static dynamic Connect()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
            service.Connect();
            return service;
        }

        static dynamic FindTask(dynamic folder)
        {
            try { return folder.GetTask(TaskName); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        }

        public static bool IsEnabled
        {
            get
            {
                dynamic service = Connect();
                dynamic task = FindTask(service.GetFolder(@"\"));
                return task != null && (bool)task.Enabled;
            }
        }

        public static void Set(bool enabled)
        {
            dynamic service = Connect();
            dynamic folder = service.GetFolder(@"\");
            Register(service, folder, enabled);
            File.WriteAllText(PreferencePath, enabled ? "true" : "false");
            Log.Info($"Start with Windows {(enabled ? "enabled" : "disabled")} via scheduled task");
        }

        static void Register(dynamic service, dynamic folder, bool enabled)
        {
            string sid = WindowsIdentity.GetCurrent().User.Value;
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "Start Stash clipboard and screenshot capture when its user signs in.";
            definition.Principal.UserId = sid;
            definition.Principal.LogonType = 3; // InteractiveToken: use the signed-in desktop, no stored password.
            definition.Principal.RunLevel = 0;
            definition.Settings.Enabled = enabled;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = 2; // Ignore a trigger while already running.
            definition.Settings.RestartCount = 3;
            definition.Settings.RestartInterval = "PT1M";
            dynamic trigger = definition.Triggers.Create(9); // Logon trigger.
            trigger.UserId = sid;
            trigger.Delay = "PT15S";
            dynamic action = definition.Actions.Create(0);
            action.Path = Executable;
            action.Arguments = "--scheduled";
            action.WorkingDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            folder.RegisterTaskDefinition(TaskName, definition, 6, sid, null, 3, null);
        }

        public static void EnsureConfigured()
        {
            try
            {
                dynamic service = Connect();
                dynamic folder = service.GetFolder(@"\");
                dynamic task = FindTask(folder);
                if (task == null)
                {
                    bool enabled = !File.Exists(PreferencePath) || File.ReadAllText(PreferencePath).Trim() != "false";
                    Register(service, folder, enabled);
                    File.WriteAllText(PreferencePath, enabled ? "true" : "false");
                    Log.Info($"Created missing startup task; enabled={enabled}");
                }
                else
                {
                    bool enabled = task.Enabled;
                    // Preserve an explicit disable in Task Scheduler, including after an app update.
                    if (!string.Equals((string)task.Definition.Actions[1].Path, Executable, StringComparison.OrdinalIgnoreCase) || (string)task.Definition.Actions[1].Arguments != "--scheduled")
                    {
                        Register(service, folder, enabled);
                        Log.Info("Updated startup task executable path");
                    }
                    File.WriteAllText(PreferencePath, enabled ? "true" : "false");
                }
            }
            catch (Exception ex) { Log.Error(ex, "startup task registration"); }
            EnsureStartMenuShortcut();
        }

        static string ShortcutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Stash.lnk");

        // Makes Stash findable in Start search. The shortcut launches the exe normally, which hands off to the task,
        // or opens the history window when Stash is already running. Written by the running app, so it lands in the
        // real Start menu rather than an editor's redirected AppData.
        static void EnsureStartMenuShortcut()
        {
            dynamic shell = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                if (File.Exists(ShortcutPath) && string.Equals((string)shell.CreateShortcut(ShortcutPath).TargetPath, Executable, StringComparison.OrdinalIgnoreCase))
                    return;
                dynamic link = shell.CreateShortcut(ShortcutPath);
                link.TargetPath = Executable;
                link.WorkingDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                link.IconLocation = Executable + ",0";
                link.Description = "Stash clipboard history (Win+V) and screen capture (Win+Shift+S)";
                link.Save();
                Log.Info("Created Start menu shortcut " + ShortcutPath);
            }
            catch (Exception ex) { Log.Error(ex, "Start menu shortcut"); }
            finally { if (shell != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
    }
}
