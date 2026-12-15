using System;
using System.Reflection;
using System.Collections.Generic;
using BepInEx.Logging;
using APIShared.ScriptExtenderFixes;
using SHCDESE.API;
using SHCDESE.API.Components.SaveData;

namespace APIShared.Savegames
{
    /// <summary>The originating route whose early atomic-save binding is being inspected.</summary>
    /// <remarks>Choosing a route is diagnostic only. It does not establish the current native caller,
    /// open a context window, register a record or authorize a save.</remarks>
    public enum PreCaptureSaveRoute
    {
        /// <summary>No concrete route. Binding preflight reports unavailable.</summary>
        Unknown = 0,
        /// <summary>A manual, quick or local autosave through the normal save producer.</summary>
        NormalSave = 1,
        /// <summary>An ordinary editor map save through the normal producer, excluding Trail export.</summary>
        EditorMap = 2,
        /// <summary>The separate managed Trail export producer.</summary>
        Trail = 3,
        /// <summary>The coordinated synchronized-save policy scope.</summary>
        Synchronized = 4,
    }

    /// <summary>Published binding information for one requested atomic-save route.</summary>
    /// <remarks>This is a point-in-time diagnostic, not current context, world lifetime, enrollment,
    /// native permission or a successful-save guarantee. Bindings can fail after a query.</remarks>
    public enum AtomicSaveRouteBinding
    {
        /// <summary>The route is not concrete, a required writer/factory binding is unavailable,
        /// or no early context binding is known for that route.</summary>
        Unavailable = 0,
        /// <summary>The protected writer, archive factory and this route's framework context producer
        /// are bound. The actual invocation must still reach its valid pre-capture window.</summary>
        FrameworkBound = 1,
        /// <summary>The writer/factory and optional Script Extender context query are bound, but the
        /// requested framework producer is not. Its current context is unverified; an active invalid
        /// normal/Trail frame can mask the query. This does not assert support for the current call.</summary>
        OptionalProviderBound = 2,
    }

    internal readonly struct PreCaptureSaveSupport
    {
        private readonly bool factory, normal, trail, synchronized, extender;

        internal PreCaptureSaveSupport(bool factory, bool normal, bool trail, bool synchronized, bool extender)
        {
            this.factory = factory;
            this.normal = normal;
            this.trail = trail;
            this.synchronized = synchronized;
            this.extender = extender;
        }

        // Every scope writes manual, quick and local autosaves, and an unknown writer route is
        // classified as such a save. Only the normal producer or the optional Script Extender provider
        // can supply that context; synchronized or Trail support alone would admit records that then
        // refuse every such save. Without it registration fails and saves proceed without the records.
        internal bool Supports(VersionedSaveScope scope) => factory && (normal || extender);

        // Inspect cached binding facts only. In particular, never invoke the optional provider
        // here: binding that delegate does not prove a usable context for this route or call.
        internal AtomicSaveRouteBinding GetBinding(bool writer, PreCaptureSaveRoute route, out string reason)
        {
            if (route != PreCaptureSaveRoute.NormalSave && route != PreCaptureSaveRoute.EditorMap &&
                route != PreCaptureSaveRoute.Trail && route != PreCaptureSaveRoute.Synchronized)
            { reason = "A concrete save route is required."; return AtomicSaveRouteBinding.Unavailable; }
            if (!writer)
            { reason = "The protected atomic save writer is unavailable."; return AtomicSaveRouteBinding.Unavailable; }
            if (!factory)
            { reason = "The archive factory binding is unavailable."; return AtomicSaveRouteBinding.Unavailable; }
            bool bound = route == PreCaptureSaveRoute.NormalSave || route == PreCaptureSaveRoute.EditorMap ? normal :
                route == PreCaptureSaveRoute.Trail ? trail : synchronized;
            if (bound)
            { reason = string.Empty; return AtomicSaveRouteBinding.FrameworkBound; }
            if (extender)
            {
                reason = "Only the optional Script Extender context provider is bound; this route's invocation context is unverified and an active invalid producer frame may mask it.";
                return AtomicSaveRouteBinding.OptionalProviderBound;
            }
            reason = "The requested route has no framework early-context binding or optional provider.";
            return AtomicSaveRouteBinding.Unavailable;
        }

        internal string MissingRoutes()
        {
            if (!factory) return "archive factory binding unavailable";
            var missing = new List<string>();
            if (!normal) missing.Add("normal game and editor saves");
            if (!trail) missing.Add("Trail exports");
            if (!synchronized) missing.Add("synchronized saves");
            if (missing.Count == 0) return null;
            return "framework context unavailable for " + string.Join(", ", missing) +
                (extender ? "; optional Script Extender provider is bound and checked per invocation" :
                    "; no optional Script Extender provider is bound");
        }

        internal static void ReportStartup(ManualLogSource log)
        {
            if (!Economy.WorkerProductionCriticalSaveRuntime.IsAvailable)
            {
                NativeApiLog.Warning(log, "ATOMIC_SAVE_SUPPORT: protected writer unavailable for all save routes.");
                return;
            }
            string missing = Economy.WorkerProductionCriticalSaveRuntime.ContextSupport.MissingRoutes();
            if (missing != null) NativeApiLog.Warning(log, "ATOMIC_SAVE_SUPPORT: " + missing + ".");
        }
    }

    // Identifies the metadata producer, not a native save permission or receipt.
    internal enum PreCaptureSaveContextSource
    {
        None = 0,
        ExtenderExport = 1,
        SynchronizedPolicy = 2,
        FrameworkTrail = 3,
        FrameworkNormal = 4,
    }

    // Optional startup binding only. No hook, registry, callback, reflection on a
    // save, loaded-filename fallback or writer attachment is installed here. A
    // caller must still own its demanded PRE-freeze native invocation; a context
    // value by itself cannot prove that capture has not already happened.
    internal sealed class PreCaptureSaveContextReader
    {
        private delegate bool ActiveContextQuery(out SaveContext context);
        private readonly ActiveContextQuery query;
        private const string Missing = "No owned early save context is available and the optional Script Extender provider is unavailable.";
        private const string NoContext = "No usable owned save context is available before archive selection.";
        private const string QueryFailed = "The active-save context query failed; context-dependent capture is unavailable.";

        private PreCaptureSaveContextReader(ActiveContextQuery query) { this.query = query; }
        internal bool HasExtenderExportProvider => query != null;

        // Resolve before touching the singleton. With old SE, no reference to the
        // new member is emitted and no unrelated capability is made unavailable.
        // Call once at the owning optional feature's startup, not from a save.
        internal static PreCaptureSaveContextReader Create(out string reason)
        {
            MethodInfo method;
            if (!TryResolve(typeof(ModSaveDataAPI), out method))
            { reason = Missing; return new PreCaptureSaveContextReader(null); }
            try { return Bind(method, ModSaveDataAPI.Instance, out reason); }
            catch (Exception) { reason = Missing; return new PreCaptureSaveContextReader(null); }
        }

        // The same exact-signature resolver/binder is exercised with controlled
        // provider objects by the existing SaveContextTests fixture. This does
        // not publish a provider replacement or mutate process-global state.
        internal static PreCaptureSaveContextReader CreateForProvider(Type type, object provider, out string reason)
        {
            MethodInfo method;
            if (!TryResolve(type, out method) || provider == null || !type.IsInstanceOfType(provider))
            { reason = Missing; return new PreCaptureSaveContextReader(null); }
            return Bind(method, provider, out reason);
        }

        private static bool TryResolve(Type type, out MethodInfo method)
        {
            method = null;
            if (type == null) return false;
            try
            {
                var contract = new ManagedMemberContract().Method(type, "TryGetActiveSaveContext", typeof(bool),
                    typeof(SaveContext).MakeByRefType());
                if (contract.FindMismatch() != null) return false;
                var candidate = type.GetMethod("TryGetActiveSaveContext", BindingFlags.Public | BindingFlags.Instance |
                    BindingFlags.DeclaredOnly, null, new[] { typeof(SaveContext).MakeByRefType() }, null);
                if (candidate == null || candidate.DeclaringType != type || candidate.ReturnType != typeof(bool) ||
                    candidate.IsStatic || candidate.ContainsGenericParameters) return false;
                var parameters = candidate.GetParameters();
                if (parameters.Length != 1 || !parameters[0].IsOut || parameters[0].IsIn || parameters[0].IsOptional) return false;
                method = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static PreCaptureSaveContextReader Bind(MethodInfo method, object provider, out string reason)
        {
            try
            {
                var read = (ActiveContextQuery)Delegate.CreateDelegate(typeof(ActiveContextQuery), provider, method, true);
                reason = string.Empty;
                return new PreCaptureSaveContextReader(read);
            }
            catch (Exception) { reason = Missing; return new PreCaptureSaveContextReader(null); }
        }

        // Query only behind the real context-dependent demand and native-owner
        // pre-freeze guards. The normal/export provider refuses after its archive
        // factory selects a context. Chore policy is a constant value for its
        // existing validated thread-local scope: a late policy read can neither
        // change transport nor attest an earlier query/capture. No native save
        // authority, operation identity or publication follows from this result.
        internal bool TryReadSnapshot(out VersionedSaveContext context,
            out PreCaptureSaveContextSource source, out string reason)
        {
            context = default;
            source = PreCaptureSaveContextSource.None;
            SaveContext observed;
            try
            {
                if (SaveContextRuntime.TryGetSynchronizedSaveContext(out observed))
                {
                    context = new VersionedSaveContext(observed.IsSaveFile, observed.IsMapEditorSave, observed.FilePath);
                    source = PreCaptureSaveContextSource.SynchronizedPolicy;
                    reason = string.Empty;
                    return true;
                }
                if (SaveContextRuntime.TryGetNormalSaveContext(out observed, out bool normalActive))
                {
                    context = new VersionedSaveContext(observed.IsSaveFile, observed.IsMapEditorSave, observed.FilePath);
                    source = PreCaptureSaveContextSource.FrameworkNormal;
                    reason = string.Empty;
                    return true;
                }
                if (normalActive) { reason = "The current normal/editor save has no usable context before archive selection."; return false; }
                if (SaveContextRuntime.TryGetTrailSaveContext(out observed, out bool trailActive))
                {
                    observed = SaveContextRuntime.NormalizeSnapshot(observed);
                    context = new VersionedSaveContext(observed.IsSaveFile, observed.IsMapEditorSave, observed.FilePath);
                    source = PreCaptureSaveContextSource.FrameworkTrail;
                    reason = string.Empty;
                    return true;
                }
                // An unidentified/nested wrapper must not borrow an outer SE export.
                if (trailActive) { reason = "The current Trail export has no usable source-map context before archive selection."; return false; }
                if (query == null) { reason = Missing; return false; }
                if (!query(out observed) || observed == null) { reason = NoContext; return false; }
                // Share the existing policy; never derive flags/path from a
                // manager getter, extension, map byte or native temporary file.
                observed = SaveContextRuntime.NormalizeSnapshot(observed);
                context = new VersionedSaveContext(observed.IsSaveFile, observed.IsMapEditorSave, observed.FilePath);
                source = PreCaptureSaveContextSource.ExtenderExport;
                reason = string.Empty;
                return true;
            }
            catch (Exception)
            {
                context = default;
                source = PreCaptureSaveContextSource.None;
                reason = QueryFailed;
                return false;
            }
        }
    }
}
