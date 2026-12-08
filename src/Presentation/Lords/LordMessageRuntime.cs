using System;
using System.Reflection;
using System.Threading;
using APIShared.Events;
using APIShared.Internal;
using BepInEx.Logging;
using CrusaderDE;
using MonoMod.RuntimeDetour;

namespace APIShared.Presentation
{
    internal static class LordMessageRuntime
    {
        private delegate void Render(GameMap self, short[] records, int count, EngineInterface.PlayState state, byte[] radar);
        private delegate void Add(OnScreenText self, global::Enums.eOnScreenText id, int a, int b, int c, int d, int e);
        private delegate void UpdateText(OnScreenText self, EngineInterface.PlayState state, bool allowExpire);
        private delegate void InitText(OnScreenText self);
        private static readonly ManagedInterceptionHook<Render> renderHook = new ManagedInterceptionHook<Render>();
        private static readonly ManagedInterceptionHook<Add> addHook = new ManagedInterceptionHook<Add>();
        private static readonly ManagedInterceptionHook<UpdateText> updateHook = new ManagedInterceptionHook<UpdateText>();
        private static readonly ManagedInterceptionHook<InitText> initHook = new ManagedInterceptionHook<InitText>();
        private static Patching.SafeIlHook ilHook;
        private static int ilApplied, managedReady, protocolReady;
        private static FieldInfo slots;
        private static int attempted, confirmed;
        private static long nextInvocation;
        private static string status = "Pending";
        private static string protocolStatus = "Pending native message protocol validation.";
        private static ManualLogSource log;
        [ThreadStatic] private static LordMessageFrame frame;
        [ThreadStatic] private static int renderDepth;
        [ThreadStatic] private static EngineInterface.PlayState notificationState;
        [ThreadStatic] private static long notificationEpoch;
        internal static readonly LordMessageTextBindings TextBindings = new LordMessageTextBindings();
        // Read per rendered buffer; flags only, so the check allocates nothing.
        internal static bool IsReady => Volatile.Read(ref managedReady) != 0 && Volatile.Read(ref ilApplied) != 0 && Volatile.Read(ref protocolReady) != 0;
        internal static string Status => IsReady ? "Ready" : Volatile.Read(ref managedReady) == 0 ? Volatile.Read(ref status) :
            Volatile.Read(ref ilApplied) == 0 ? "Unavailable: " + (ilHook?.Diagnostic ?? "IL edit missing.") : Volatile.Read(ref protocolStatus);
        // Table-address patterns alone cannot prove the complete record-production/control-flow contract.
        // Until another native identity receives that audit, keep only this broker hash-bound.
        internal static void InitializeNative(string nativeHash)
        {
            bool audited = string.Equals(nativeHash, NativeLordMessageCatalog.NativeHash, StringComparison.OrdinalIgnoreCase);
            Volatile.Write(ref protocolStatus, audited ? "Ready" : "Unavailable: native Lord presentation protocol has not been audited for this game binary.");
            Volatile.Write(ref protocolReady, audited ? 1 : 0);
            if (!audited) Error("LORD_MESSAGES_NATIVE_PROTOCOL: " + Volatile.Read(ref protocolStatus));
            else if (!IsReady) Error("LORD_MESSAGES_UNAVAILABLE: native protocol audited, but " + Status);
            else Info("LORD_MESSAGES_READY: audited native message protocol and permanent Unity presentation hooks ready.");
        }

        internal static void Initialize(ManualLogSource logger)
        {
            if (Interlocked.Exchange(ref attempted, 1) != 0) return;
            log = logger;
            try
            {
                var method = typeof(GameMap).GetMethod("processTestMap", new[] { typeof(short[]), typeof(int), typeof(EngineInterface.PlayState), typeof(byte[]) });
                if (method == null || !method.IsPublic || method.ReturnType != typeof(void)) throw new MissingMethodException("Public GameMap.processTestMap contract changed.");
                LordMessageIlContract.Validate(method);
                slots = typeof(OnScreenText).GetField("OSTs", BindingFlags.Instance | BindingFlags.NonPublic);
                if (slots == null || slots.FieldType != typeof(OnScreenText.OST[]) || slots.IsStatic) throw new MissingFieldException("OST slot contract changed.");
                ValidatePublicMembers();
                string assets = LordMessageAssets.Initialize();
                if (assets != null) Error("LORD_MESSAGE_MOD_ASSETS_UNAVAILABLE: Vanilla and text replacement remain available; " + assets);
                // Permanent once applied. A later rebuild of processTestMap that cannot place the edit
                // keeps every other patch of the method and only pauses Lord messages.
                if (!Patching.SafeIlHook.TryInstall(APISharedPlugin.PluginGuid, "APIShared.LordMessages", method,
                    LordMessageIlContract.Apply, logger, out ilHook, out string ilFailure))
                    throw new InvalidOperationException(ilFailure);
                ilHook.Rebuilt += hook => Volatile.Write(ref ilApplied, hook.IsApplied ? 1 : 0);
                Volatile.Write(ref ilApplied, ilHook.IsApplied ? 1 : 0);
                renderHook.Install(typeof(GameMap), "processTestMap", typeof(void),
                    new[] { typeof(short[]), typeof(int), typeof(EngineInterface.PlayState), typeof(byte[]) }, RenderMessages, "LordMessageRender");
                addHook.Install(typeof(OnScreenText), "addOSTEntry", typeof(void),
                    new[] { typeof(global::Enums.eOnScreenText), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) }, AddText, "LordMessageTextBind");
                updateHook.Install(typeof(OnScreenText), "updateOST", typeof(void),
                    new[] { typeof(EngineInterface.PlayState), typeof(bool) }, Update, "LordMessageTextRender");
                initHook.Install(typeof(OnScreenText), "initOST", typeof(void), Type.EmptyTypes, Init, "LordMessageTextReset");
                if (!ApiShared.Current.TryGetMissionLifecycle(APISharedPlugin.PluginGuid, out var lifecycle, out var diagnostic) ||
                    !lifecycle.TryRegisterObserver("Presentation.LordMessages", Reset, Reset, Reset, out diagnostic))
                    throw new InvalidOperationException(diagnostic?.Reason ?? "Mission lifetime unavailable.");
                NotificationSubtitleHud.Install(logger);
                Volatile.Write(ref status, "Ready");
                Volatile.Write(ref managedReady, 1);
                Info("LORD_MESSAGES_MANAGED_READY: permanent Unity hooks; awaiting independent native protocol validation.");
            }
            catch (Exception error) { Volatile.Write(ref status, "Unavailable: " + error.Message); Error("Lord message presentation unavailable: " + error); }
        }
        private static void ValidatePublicMembers()
        {
            foreach (var spec in new[] {
                Tuple.Create(typeof(SFXManager), "playSpeech", new[] { typeof(int), typeof(string), typeof(float), typeof(bool), typeof(bool) }),
                Tuple.Create(typeof(SFXManager), "playBink", new[] { typeof(string), typeof(bool), typeof(bool) }),
                Tuple.Create(typeof(OnScreenText), "getOST", new[] { typeof(global::Enums.eOnScreenText), typeof(bool).MakeByRefType(), typeof(bool).MakeByRefType(), typeof(bool) }) })
            {
                MethodInfo method = spec.Item1.GetMethod(spec.Item2, BindingFlags.Public | BindingFlags.Instance, null, spec.Item3, null);
                if (method == null) throw new MissingMethodException("Real game public member changed: " + spec.Item2);
            }
            var property = typeof(MainViewModel).GetProperty("OST_Message_Bar_Text", BindingFlags.Public | BindingFlags.Instance);
            if (property == null || property.PropertyType != typeof(string) || property.GetSetMethod() == null) throw new MissingMemberException("Public message text setter changed.");
        }
        private static void Reset(MissionLifecycleNotification notification)
        {
            if (notification.Context.SessionId < TextBindings.Session) return;
            TextBindings.Reset(notification.Context.SessionId);
            NotificationSubtitleHud.Clear();
            NotificationPresentations.Reset();
        }
        private static void Init(OnScreenText self)
        {
            TextBindings.Clear();
            NotificationSubtitleHud.Clear();
            NotificationPresentations.Reset();
            initHook.Original(self);
        }
        private static void AddText(OnScreenText self, global::Enums.eOnScreenText id, int a, int b, int c, int d, int e)
        {
            bool retiringText = id == global::Enums.eOnScreenText.OST_MESSAGE_BAR && TextBindings.HasBinding;
            if (id == global::Enums.eOnScreenText.OST_MESSAGE_BAR)
            {
                TextBindings.Clear();
                NotificationPresentations.RetireText();
                NotificationSubtitleHud.Clear();
            }
            addHook.Original(self, id, a, b, c, d, e);
            if (!retiringText) return;
            try {
                // Vanilla does not flag MESSAGE_BAR selector changes while its reused slot stays active.
                // Retiring our own visible text must therefore request one normal refresh, even for Keep.
                var slot = GetMessageSlot(self);
                if (slot != null) slot.wasTurnedOnOrChanged = true;
            } catch (Exception error) { Error("Lord message original text refresh failed: " + error); }
        }
        private static void Update(OnScreenText self, EngineInterface.PlayState state, bool allowExpire)
        {
            bool nested = NotificationSubtitleHud.IsUpdating;
            var previous = NotificationSubtitleHud.Enter(self);
            try { updateHook.Original(self, state, allowExpire); }
            finally { NotificationSubtitleHud.Exit(previous, nested); }
            if (!TextBindings.HasBinding) return;
            try {
                bool off = false, changed = false;
                var slot = self.getOST(global::Enums.eOnScreenText.OST_MESSAGE_BAR, ref off, ref changed, false);
                if (slot == null) { TextBindings.Clear(); return; }
                if (!TextBindings.TryGet(slot, out var text)) return;
                string value = text.Resolve();
                // Existing text update is the only clock; no frame/tick publisher or visibility extension.
                if (MainViewModel.Instance.OST_Message_Bar_Text != value) MainViewModel.Instance.OST_Message_Bar_Text = value;
            } catch (Exception error) { TextBindings.Clear(); Error("Lord message text replacement failed: " + error); }
        }
        private static OnScreenText.OST GetMessageSlot(OnScreenText self)
        {
            var array = (OnScreenText.OST[])slots.GetValue(self);
            int slot = (int)global::Enums.eOnScreenText.OST_MESSAGE_BAR;
            return array != null && slot >= 0 && slot < array.Length ? array[slot] : null;
        }
        private static void RenderMessages(GameMap self, short[] records, int count, EngineInterface.PlayState state, byte[] radar)
        {
            bool nested = renderDepth++ != 0 || frame != null;
            var outer = frame;
            var previousState = notificationState;
            long previousEpoch = notificationEpoch;
            var dispatch = NotificationPresentations.SuspendDispatch();
            notificationState = !nested && NotificationPresentations.IsAvailable && UnityMainThreadDispatch.IsMainThread &&
                NotificationTransport.MatchesBuffer(state, records, count) ? state : null;
            notificationEpoch = NotificationPresentations.Epoch;
            // A recursive original and any further recursion must not consume the outer IL-site context.
            if (nested) frame = null;
            try {
                // A buffer without a complete message header can select nothing; skip the frame allocation.
                if (!nested && IsReady && LordMessageEvents.Registry.CanNotify && LordMessageGroups.HasCandidateHeader(records, count))
                    Begin(records, count, state, LordMessageEvents.Registry);
                renderHook.Original(self, records, count, state, radar);
            }
            finally
            {
                notificationState = previousState;
                notificationEpoch = previousEpoch;
                NotificationPresentations.ExitDispatch(dispatch);
                frame = outer;
                renderDepth--;
            }
        }
        internal static LordMessageFrame Begin(short[] records, int count, EngineInterface.PlayState state,
            InterceptionEvent<LordMessageMutation, LordMessagePostEventArgs> registry)
        {
            int capacity = records == null ? 0 : records.Length / LordMessageGroups.Words;
            if (count < 0) { count = 0; while (count < capacity && records[count * LordMessageGroups.Words] >= 0) count++; }
            var current = new LordMessageFrame(frame, records, Math.Min(count, capacity), state,
                Interlocked.Increment(ref nextInvocation), registry);
            frame = current; return current;
        }
        internal static void End(LordMessageFrame current)
        { if (ReferenceEquals(frame, current)) frame = current.Previous; }

        internal static void Text(OnScreenText self, global::Enums.eOnScreenText id, int a, int b, int c, int d, int e, int index)
        {
            var current = frame;
            long session = TextBindings.Session;
            LordMessageMutation replacement = null;
            if (current != null && id == global::Enums.eOnScreenText.OST_MESSAGE_BAR)
            {
                try { replacement = current.Select(index); }
                catch (Exception error) { current.Abandon(); Error("Lord message selection failed; original retained: " + error); }
            }
            self.addOSTEntry(id, a, b, c, d, e); // Original call remains outside selection error handling.
            bool replace = replacement != null && replacement.Text.Kind != LordMessageSourceKind.Original;
            NotificationPresentationRecord record = default;
            bool tracked = id == global::Enums.eOnScreenText.OST_MESSAGE_BAR && TryGetNotification(index, out record) &&
                record.HeaderIndex == index && record.Section == a && record.TextIndex == b;
            if (!tracked && id == global::Enums.eOnScreenText.OST_MESSAGE_BAR) NotificationPresentations.ForgetRendered();
            if (!tracked && !replace) return;
            try {
                var slot = GetMessageSlot(self);
                if (replace) TextBindings.Bind(slot, replacement.Text, session);
                if (tracked && notificationEpoch == NotificationPresentations.Epoch)
                {
                    if (slot != null)
                    {
                        slot.wasTurnedOnOrChanged = true;
                        NotificationSubtitleHud.Bind(self, slot, record);
                    }
                    NotificationPresentations.Observe(record, notificationEpoch, text: slot != null);
                }
            } catch (Exception error) { Error("Lord message text binding failed: " + error); }
        }
        private static bool TryGetNotification(int index, out NotificationPresentationRecord record)
        {
            record = default;
            return notificationState != null && notificationEpoch == NotificationPresentations.Epoch &&
                NotificationTransport.TryGet(notificationState, index, out record);
        }
        internal static void Speech(SFXManager self, int channel, string path, float volume, bool ignoreMuting, bool ignorePause, int index)
        {
            var current = frame;
            var selected = current?.AtAudio(index);
            bool tracked = TryGetNotification(index, out var record) && record.AudioIndex == index;
            var previous = tracked ? NotificationPresentations.EnterDispatch(record, speech: true) : NotificationPresentations.SuspendDispatch();
            try
            {
                self.playSpeech(channel, selected == null || selected.Audio.Kind == LordMessageSourceKind.Original ? path : selected.Audio.Path,
                    volume, ignoreMuting, ignorePause);
                if (tracked) NotificationPresentations.Observe(record, notificationEpoch);
            }
            finally { NotificationPresentations.ExitDispatch(previous); }
        }
        internal static bool TryForwardSpeech(SFXManager self, int channel, string path, float volume, bool ignoreMuting, bool ignorePause,
            int index, EngineInterface.PlayState state)
        {
            if (frame?.AtAudio(index) != null)
            {
                Speech(self, channel, path, volume, ignoreMuting, ignorePause, index);
                return true;
            }
            if (!TryGetNotification(index, out var record) || record.AudioIndex != index) return false;

            var previous = NotificationPresentations.EnterDispatch(record, speech: true);
            try
            {
                Audio.UnitVoiceRuntime.Play(self, channel, path, volume, ignoreMuting, ignorePause, state);
                NotificationPresentations.Observe(record, notificationEpoch);
                return true;
            }
            finally { NotificationPresentations.ExitDispatch(previous); }
        }
        internal static void Video(SFXManager self, string path, bool loop, bool waitForSpeech, int index)
        {
            var current = frame;
            var selected = current?.AtVideo(index);
            bool tracked = TryGetNotification(index, out var record) && record.VideoIndex == index;
            var previous = tracked ? NotificationPresentations.EnterDispatch(record) : NotificationPresentations.SuspendDispatch();
            var before = tracked ? self.requestBinkPlaybackURI : null;
            try
            {
                self.playBink(selected == null || selected.Video.Kind == LordMessageSourceKind.Original ? path : selected.Video.Path, loop, waitForSpeech);
                if (tracked)
                {
                    var after = self.requestBinkPlaybackURI;
                    NotificationPresentations.Observe(record, notificationEpoch, request: ReferenceEquals(before, after) ? null : after);
                }
                else NotificationPresentations.ForgetRendered();
            }
            finally { NotificationPresentations.ExitDispatch(previous); }
            if (selected == null) return;
            current.Complete();
            if (Volatile.Read(ref confirmed) == 0 && Interlocked.Exchange(ref confirmed, 1) == 0)
                Info("LORD_MESSAGES_PRESENTATION_CONFIRMED: real grouped message dispatched after startup cleanup.");
        }
        private static void Info(string message) { try { NativeApiLog.Info(log, message); } catch { } }
        private static void Error(string message) { try { NativeApiLog.Error(log, message); } catch { } }
    }

    internal sealed class LordMessageFrame
    {
        internal readonly LordMessageFrame Previous;
        private readonly short[] records;
        private readonly int count;
        private readonly EngineInterface.PlayState state;
        private readonly long invocation;
        private readonly InterceptionEvent<LordMessageMutation, LordMessagePostEventArgs> registry;
        private LordMessageGroup group;
        private InterceptionEvent<LordMessageMutation, LordMessagePostEventArgs>.Invocation pending;
        internal LordMessageFrame(LordMessageFrame previous, short[] records, int count, EngineInterface.PlayState state, long invocation,
            InterceptionEvent<LordMessageMutation, LordMessagePostEventArgs> registry)
        { Previous = previous; this.records = records; this.count = count; this.state = state; this.invocation = invocation; this.registry = registry; }
        internal LordMessageMutation Select(int index)
        {
            Abandon();
            if (!registry.CanNotify || !LordMessageGroups.TryMatch(records, count, index, out group)) return null;
            var context = new LordMessageContext(invocation, index, group.Section, group.TextIndex, group.Lord, group.Player, group.Type,
                state.speechFileName, state.binkFileName);
            pending = registry.Begin(new LordMessageMutation(context));
            return pending.Pre;
        }
        internal LordMessageMutation AtAudio(int index) => pending.IsActive && group.Audio == index ? pending.Pre : null;
        internal LordMessageMutation AtVideo(int index) => pending.IsActive && group.Video == index ? pending.Pre : null;
        internal void Complete()
        {
            var value = pending; pending = default;
            if (value.IsActive && value.HasPostObservers) value.Complete(value.Pre, LordMessageEvents.PostFactory);
        }
        internal void Abandon() { pending = default; group = default; }
    }

    // Slot identity alone is insufficient: Vanilla reuses the same OST for every message.
    // Every Add/init/session boundary retires the immutable binding, including identical text selectors.
    internal sealed class LordMessageTextBindings
    {
        private sealed class Binding
        {
            internal readonly object Slot;
            internal readonly LordMessageText Text;
            internal readonly long Generation;
            internal Binding(object slot, LordMessageText text, long generation) { Slot = slot; Text = text; Generation = generation; }
        }
        private Binding binding;
        private long generation;
        private long session;
        private readonly object sync = new object();
        internal long Session => Interlocked.Read(ref session);
        internal bool HasBinding => Volatile.Read(ref binding) != null;
        internal void Reset(long sessionId)
        {
            lock (sync) {
                if (sessionId < session) return; // Delayed cleanup for an older session cannot retire a newer message.
                Interlocked.Exchange(ref session, sessionId);
                ClearCore();
            }
        }
        internal void Clear() { lock (sync) ClearCore(); }
        private void ClearCore() { Interlocked.Increment(ref generation); Volatile.Write(ref binding, null); }
        internal void Bind(object slot, LordMessageText text, long expectedSession = -1)
        {
            if (slot == null || text == null) return;
            lock (sync) {
                if (expectedSession >= 0 && expectedSession != session) return;
                Volatile.Write(ref binding, new Binding(slot, text, generation));
            }
        }
        internal bool TryGet(object slot, out LordMessageText text)
        {
            var value = Volatile.Read(ref binding);
            text = value != null && value.Generation == Interlocked.Read(ref generation) && ReferenceEquals(value.Slot, slot) ? value.Text : null;
            return text != null;
        }
    }
}
