using APIShared.Internal;
using APIShared.Localization;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using CrusaderDE;
using Noesis;
using SHCDESE.API;
using SHCDESE.API.Components.ModManager;
using SHCDESE.NoesisUtil;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using Path = System.IO.Path;

namespace APIShared.ScriptExtenderFixes
{
    internal sealed class NestedModWarning : ILogListener, INoesisElementBindingAware
    {
        private readonly ManualLogSource log;
        private readonly NestedModWarningStartup startup = new NestedModWarningStartup();
        private FrameworkElement host;
        private MainViewModel main;
        private bool queued, finished;
        private string message;

        private NestedModWarning(ManualLogSource log) { this.log = log; }

        internal static void Initialize(ManualLogSource log)
        {
            var warning = new NestedModWarning(log);
            Logger.Listeners.Add(warning);
            try { GameXAMLManagerAPI.Instance.RegisterBinding("APISharedNestedModWarningHost", warning); }
            catch (Exception error) { NativeApiLog.Warning(log, "Nested mod warning menu binding failed: " + error.Message); }
        }

        // The listener and menu binding are rooted independently of the early BepInEx component.
        // Queue off the log delivery before removing the listener or writing to the log.
        public void LogEvent(object sender, LogEventArgs args)
        {
            if (startup.TryBegin(args.Source.SourceName, args.Data as string))
                UnityMainThreadDispatch.TryEnqueue(Capture);
        }

        public void Dispose() { }

        private void Capture()
        {
            Logger.Listeners.Remove(this);
            try
            {
                string root = Paths.PluginPath;
                var plugins = Chainloader.PluginInfos.Values.Select(plugin =>
                    (plugin.Metadata.GUID, plugin.Metadata.Name, plugin.Location)).ToArray();
                var registered = GameAssetModManager.Instance.GetRegisteredAssetDirectories()
                    .Select(entry => entry.Key.GUID).ToArray();
                var findings = NestedModInstallation.Find(root, plugins, registered)
                    .OrderBy(item => item.Directory, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var item in findings)
                    NativeApiLog.Warning(log, $"NESTED_MOD_INSTALLATION: {item.Name} [{item.Guid}] at [{item.Directory}]. " +
                        $"The Extender did not register its manifest. Move the entire mod folder directly under [{root}] with the game closed, then restart.");
                if (findings.Length == 0) { Finish(); return; }

                var first = findings[0];
                string relative = Path.GetFullPath(first.Directory).Substring(
                    Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1);
                message = UiText.Get("NestedModWarning.Message", "Mod", first.Name, "Folder", Path.Combine("BepInEx", "plugins", relative));
                if (findings.Length > 1)
                    message += "\n\n" + UiText.Get("NestedModWarning.More");
                QueuePresentation();
            }
            catch (Exception error)
            {
                Finish();
                NativeApiLog.Warning(log, "Nested mod installation check failed: " + error.Message);
            }
        }

        void INoesisElementBindingAware.OnNoesisElementBound(FrameworkElement element)
        {
            if (finished || !UnityMainThreadDispatch.IsMainThread || ReferenceEquals(host, element)) return;
            Detach();
            host = element;
            host.Loaded += OnLoaded;
            host.Unloaded += OnUnloaded;
            QueuePresentation();
        }

        private void OnLoaded(object sender, RoutedEventArgs args) => QueuePresentation();
        private void OnUnloaded(object sender, RoutedEventArgs args) => Detach();
        private void OnMainChanged(object sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(MainViewModel.Show_Frontend_MainMenu):
                case nameof(MainViewModel.Show_IntroSequence):
                case nameof(MainViewModel.Show_HUD_Confirmation):
                case nameof(MainViewModel.Show_HUD_ConfirmationMP):
                case nameof(MainViewModel.Show_HUD_ConfirmationSM):
                case nameof(MainViewModel.Show_HUD_ConfirmationSands):
                case null:
                case "":
                    QueuePresentation();
                    break;
            }
        }

        private void QueuePresentation()
        {
            if (finished || queued || message == null || host == null || !UnityMainThreadDispatch.IsMainThread) return;
            queued = UnityMainThreadDispatch.TryEnqueue(Present);
        }

        private void Present()
        {
            queued = false;
            if (finished || host == null || !host.IsLoaded) return;
            var current = MainViewModel.Instance;
            if (!ReferenceEquals(main, current))
            {
                if (main != null) main.PropertyChanged -= OnMainChanged;
                main = current;
                if (main != null) main.PropertyChanged += OnMainChanged;
            }
            if (main == null || !MainViewModel.viewModelLoaded || main.FrontEndMenu == null) return;
            // The zero-size binding host is only a lifecycle signal. The view model owns menu visibility.
            bool menuReady = main.Show_Frontend_MainMenu && !main.Show_IntroSequence;
            bool dialogOpen = main.Show_HUD_Confirmation || main.Show_HUD_ConfirmationMP ||
                main.Show_HUD_ConfirmationSM || main.Show_HUD_ConfirmationSands;
            if (!startup.TryPresent(menuReady, dialogOpen)) return;

            string body = message;
            Finish();
            try
            {
                HUD_ConfirmationPopup.ShowConfirmationOKMessage(UiText.Get("NestedModWarning.Title"), () => { }, body);
                // The standard 270-pixel panel clips the wrapped path and repair instructions.
                current.ConfirmationPanelHeight = "480";
                current.ConfirmationPanelHeightView = "585";
                HUD_ConfirmationPopup.ConfirmationHeight = 480;
                current.FrontEndMenu.UpdateFrontMenuPopupScale();
            }
            catch (Exception error) { NativeApiLog.Warning(log, "Nested mod warning popup failed: " + error.Message); }
        }

        private void Finish()
        {
            finished = true;
            message = null;
            Detach();
        }

        private void Detach()
        {
            if (main != null) main.PropertyChanged -= OnMainChanged;
            main = null;
            if (host == null) return;
            host.Loaded -= OnLoaded;
            host.Unloaded -= OnUnloaded;
            host = null;
        }
    }

    internal sealed class NestedModWarningStartup
    {
        private int started;
        private bool presented;

        // This is also the completion marker observed by the existing dependency bootstrap.
        internal bool TryBegin(string source, string message) =>
            source == "BepInEx" && message == "Chainloader startup complete" &&
            Interlocked.Exchange(ref started, 1) == 0;

        // Called only on Unity when the runtime has a report to present.
        internal bool TryPresent(bool menuReady, bool dialogOpen)
        {
            if (Volatile.Read(ref started) == 0 || !menuReady || dialogOpen || presented) return false;
            presented = true;
            return true;
        }
    }
}
