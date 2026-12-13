using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using R3;
using SHCDESE.API;
using SHCDESE.API.Components.Network;
using SHCDESE.EventAPI;
using Steamworks;

namespace APIShared.Networking
{
    // Both transports use the Extender's existing raw dispatch. Only this type owns the carrier.
    internal static class StablePacketRuntime
    {
        internal const short CarrierPacketId = 1004;
        private const int SteamHeaderBytes = sizeof(short) + sizeof(int);
        private const int MaximumSteamEnvelopeBytes = StablePacketEnvelope.MaximumMessageBodyBytes +
            StablePacketKey.MaximumKeyBytes + 8; // fixarray, bin8 key and bin32 body headers
        internal const int MaximumParkedFrameBytes = SteamHeaderBytes + MaximumSteamEnvelopeBytes;
        private static readonly StablePacketRoutes Routes = new StablePacketRoutes();
        private static readonly Func<bool> CaptureChore = () => NativeChoreDispatch.TryCapture(CarrierPacketId, out _);
        private static IDisposable carrierSubscription;
        private static int receiveFailureReported;

        internal static bool IsReady => Volatile.Read(ref carrierSubscription) != null;
        internal static bool IsChoreBackendReady =>
            NativeChoreContext.IsReady && NativeChoreDispatch.IsReady && NativeChoreTransport.IsReady;

        internal static PacketRouteBackend AgreementBackend => !IsReady ? PacketRouteBackend.CarrierUnavailable :
            Routes.HasChoreRoutes && !IsChoreBackendReady ? PacketRouteBackend.ChoreUnavailable : PacketRouteBackend.Ready;

        // Called after the Extender's LibraryLoaded subscribers, before consumer registration.
        internal static void Initialize()
        {
            if (IsReady) return;
            if (!Internal.UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Stable carrier initialization requires the Unity main thread.");

            R3PacketEventHook<StablePacketEnvelope> hook = BindCarrier(GameNetworkAPI.Instance);

            var subscription = hook.GetBaseHook().Observable.Subscribe(args =>
            {
                if (args?.Phase != EventHookPhase.Post || args.PacketId != CarrierPacketId) return;
                ulong? sender = args.SenderSteamId.HasValue ? args.SenderSteamId.Value.m_SteamID : (ulong?)null;
                Receive(args.Packet, sender);
            });
            Volatile.Write(ref carrierSubscription, subscription);
        }

        internal static R3PacketEventHook<StablePacketEnvelope> BindCarrier(GameNetworkAPI api)
        {
            MethodInfo bind = ResolveCarrierRegistration(api);
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            var field = typeof(GameNetworkAPI).GetField("_packetHandlers", instance);
            if (field?.FieldType != typeof(Dictionary<short, IPacketR3Handler>) ||
                !(field.GetValue(api) is Dictionary<short, IPacketR3Handler> handlers))
                throw new InvalidOperationException("Script Extender's carrier handler table is unavailable.");
            if (handlers.ContainsKey(CarrierPacketId))
                throw new InvalidOperationException("Stable carrier packet " + CarrierPacketId + " already has a Script Extender handler.");

            R3PacketEventHook<StablePacketEnvelope> hook;
            try
            {
                hook = bind.Invoke(api, new object[] { (CustomNetworkPacketType)CarrierPacketId })
                    as R3PacketEventHook<StablePacketEnvelope>;
            }
            catch (TargetInvocationException error)
            {
                throw new InvalidOperationException("Could not bind the stable carrier packet " + CarrierPacketId + ".",
                    error.InnerException ?? error);
            }
            if (hook == null || hook.GetPacketId() != CarrierPacketId ||
                !handlers.TryGetValue(CarrierPacketId, out var registered) || !ReferenceEquals(hook, registered))
                throw new InvalidOperationException("Script Extender did not register the expected stable carrier.");
            return hook;
        }

        private static MethodInfo ResolveCarrierRegistration(GameNetworkAPI api)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            Type apiType = typeof(GameNetworkAPI);
            var nextId = apiType.GetField("_nextAvailablePacketId", instance);
            Type packetIds = typeof(CustomNetworkPacketType);
            // Built-in values occupy named IDs below the Extender's dynamic range.
            if (!Enum.IsDefined(packetIds, "CustomPacketStart") ||
                Convert.ToInt16(Enum.Parse(packetIds, "CustomPacketStart")) > CarrierPacketId ||
                Enum.IsDefined(packetIds, (CustomNetworkPacketType)CarrierPacketId) ||
                nextId?.FieldType != typeof(short) || (short)nextId.GetValue(api) <= CarrierPacketId)
                throw new InvalidOperationException("Script Extender's built-in or dynamic IDs no longer leave room for the stable carrier.");

            var method = apiType.GetMethod("GetPacketEventFor", instance, null,
                new[] { packetIds }, null);
            if (method == null || !method.IsGenericMethodDefinition || method.GetGenericArguments().Length != 1)
                throw new MissingMethodException("Script Extender explicit packet registration contract is unavailable.");

            MethodInfo closed = method.MakeGenericMethod(typeof(StablePacketEnvelope));
            if (closed.ReturnType != typeof(R3PacketEventHook<StablePacketEnvelope>))
                throw new InvalidOperationException("Script Extender explicit packet registration has an unexpected return type.");
            return closed;
        }

        internal static void Register(StablePacketKey key, Action<byte[], ulong?> receive, bool required = true)
        {
            if (!IsReady || !Internal.UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Stable packet registration requires the initialized carrier on the Unity thread.");
            if (key.IsValid && key.Transport != StablePacketTransport.Message)
                NativeChoreDispatch.AddDemand(CarrierPacketId);
            Routes.Register(key, receive, required);
        }

        internal static PacketRouteKeys CaptureAgreementKeys() => Routes.CaptureAgreementKeys();

        internal static byte[] Encode(StablePacketKey key, byte[] body) =>
            GameNetworkAPI.Serialize(new StablePacketEnvelope(key, body));

        internal static int GetMaximumChoreBodyBytes(StablePacketKey key, int maximumPayloadBytes) =>
            StablePacketEnvelope.MaximumChoreBodyBytes(key, maximumPayloadBytes);

        internal static int MaximumMessageBodyBytes => StablePacketEnvelope.MaximumMessageBodyBytes;

        internal static bool FitsOutboundSteamFrame(int envelopeBytes) =>
            envelopeBytes <= Constants.k_cbMaxSteamNetworkingSocketsMessageSizeSend - SteamHeaderBytes;

        // The patched game's normal Steam receive path is unavailable while the loading flow is
        // between lobbies. Its parked pump gets these bytes and the peer from Steam directly.
        internal static bool TryDispatchParkedSteamFrame(byte[] fullFrame, ulong sender)
        {
            if (!IsReady || sender == 0 || !TryExtractSteamEnvelope(fullFrame, out var envelopeBytes))
                return false;
            try
            {
                StablePacketEnvelope envelope = GameNetworkAPI.Deserialize<StablePacketEnvelope>(envelopeBytes);
                if (envelope?.Key.Transport != StablePacketTransport.Message) return false;
                Receive(envelope, sender);
                return true;
            }
            catch (Exception error)
            {
                ReportReceiveFailure(error);
                return false;
            }
        }

        internal static bool TryExtractSteamEnvelope(byte[] fullFrame, out byte[] envelope)
        {
            envelope = null;
            if (fullFrame == null || fullFrame.Length <= SteamHeaderBytes ||
                (short)(fullFrame[0] | fullFrame[1] << 8) != CarrierPacketId)
                return false;

            int size = fullFrame.Length - SteamHeaderBytes;
            if (size > MaximumSteamEnvelopeBytes) return false;
            int declaredSize = fullFrame[2] | fullFrame[3] << 8 | fullFrame[4] << 16 | fullFrame[5] << 24;
            if (declaredSize != size) return false;

            envelope = new byte[size];
            Buffer.BlockCopy(fullFrame, SteamHeaderBytes, envelope, 0, size);
            return true;
        }

        private static void Receive(StablePacketEnvelope packet, ulong? sender)
        {
            try { Routes.TryDispatch(packet, sender, CaptureChore); }
            catch (Exception error) { ReportReceiveFailure(error); }
        }

        private static void ReportReceiveFailure(Exception error)
        {
            if (Interlocked.Exchange(ref receiveFailureReported, 1) != 0) return;
            Internal.UnityMainThreadDispatch.TryEnqueue(() =>
                NativeApiLog.Error(ApiSharedRuntime.ProcessInstance.Logger,
                    "Stable packet receive failed: " + error));
        }
    }

    internal sealed class StablePacketRoutes
    {
        private readonly struct Route
        {
            internal Route(Action<byte[], ulong?> receive, bool required)
            { Receive = receive; Required = required; }
            internal readonly Action<byte[], ulong?> Receive;
            internal readonly bool Required;
        }

        private readonly object registrationGate = new object();
        private Dictionary<StablePacketKey, Route> routes = new Dictionary<StablePacketKey, Route>();

        internal void Register(StablePacketKey key, Action<byte[], ulong?> receive, bool required = true)
        {
            if (!key.IsValid) throw new ArgumentException("Invalid stable packet route.", nameof(key));
            if (receive == null) throw new ArgumentNullException(nameof(receive));

            lock (registrationGate)
            {
                if (routes.ContainsKey(key))
                    throw new InvalidOperationException("Stable packet route already exists: " + key.OwnerGuid + "/" +
                        key.RegistrationId + " (" + key.Transport + " v" + key.ProtocolVersion + ").");

                var next = new Dictionary<StablePacketKey, Route>(routes)
                {
                    { key, new Route(receive, required || key.Transport != StablePacketTransport.Message) }
                };
                Volatile.Write(ref routes, next);
            }
        }

        internal PacketRouteKeys CaptureAgreementKeys()
        {
            var snapshot = Volatile.Read(ref routes);
            return new PacketRouteKeys(CaptureKeys(snapshot.Keys),
                CaptureKeys(snapshot.Where(pair => pair.Value.Required).Select(pair => pair.Key)));
        }

        private static string[] CaptureKeys(IEnumerable<StablePacketKey> keys) => keys.Select(key => key.AgreementKey)
            .OrderBy(identity => identity, StringComparer.Ordinal).ToArray();

        internal bool HasChoreRoutes => Volatile.Read(ref routes).Keys.Any(key => key.Transport != StablePacketTransport.Message);

        internal bool TryDispatch(StablePacketEnvelope packet, ulong? sender, Func<bool> hasChoreContext)
        {
            if (packet == null || sender == 0 ||
                !Volatile.Read(ref routes).TryGetValue(packet.Key, out var route))
                return false;

            bool requiresSteam = packet.Key.Transport == StablePacketTransport.Message;
            if (requiresSteam != sender.HasValue || !requiresSteam && !hasChoreContext()) return false;

            route.Receive(packet.Body, sender);
            return true;
        }
    }

    internal readonly struct PacketRouteKeys
    {
        internal PacketRouteKeys(string[] all, string[] required) { All = all; Required = required; }
        internal readonly string[] All;
        internal readonly string[] Required;
    }
}
