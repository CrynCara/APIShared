using System;
using System.Collections.Generic;
using System.Reflection;
using MessagePack;
using SHCDESE.API;

namespace APIShared.Networking
{
    /// <summary>Owner-bound packet registration. Obtain through ApiShared.ForMod(yourGuid).Network.</summary>
    /// <remarks>
    /// Register once on the Unity thread after the Extender's built-in LibraryLoaded registration.
    /// Stable channels have an explicit owner, name, transport and protocol version and can register
    /// in any order. Legacy channels use order-dependent Extender IDs. Every peer needs compatible
    /// routes, explicit MessagePack formatters and payload semantics. Channels and subscriptions are
    /// rooted until process exit; toggle features with IsEnabled. Chore enablement and validation
    /// must agree across peers.
    /// Register all stable routes before entering a multiplayer lobby. They are required on every
    /// peer even when a feature is disabled. All stable sends require the initialized Unity thread.
    /// </remarks>
    public sealed class ModNetworkClient
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<Tuple<string, string>, object> Registrations = new Dictionary<Tuple<string, string>, object>();
        private static readonly HashSet<Tuple<Type, string>> PacketKinds = new HashSet<Tuple<Type, string>>();
        private static readonly Dictionary<string, HashSet<Type>> LegacyReservations =
            new Dictionary<string, HashSet<Type>>(StringComparer.Ordinal);
        private static readonly MethodInfo ReserveLegacyMethod = typeof(ModNetworkClient).GetMethod(
            nameof(ReserveLegacy), BindingFlags.NonPublic | BindingFlags.Static);
        internal ModNetworkClient(string ownerGuid) { OwnerGuid = ownerGuid; }
        /// <summary>The caller's stable plugin GUID; arbitrary foreign GUIDs are supported.</summary>
        public string OwnerGuid { get; }

        /// <summary>Reserves a legacy packet list in the given order on the initialized Unity thread.</summary>
        /// <remarks>Call once per owner before settings, feature handlers or other callers can allocate these types.
        /// This leaves Extender numbering intact and is intended for legacy channels.</remarks>
        public void ReservePacketTypes(params Type[] packetTypes)
        {
            RequireRegistrationThread();
            if (packetTypes == null) throw new ArgumentNullException(nameof(packetTypes));
            var ordered = (Type[])packetTypes.Clone();
            var types = new HashSet<Type>();
            foreach (var type in ordered)
            {
                if (type == null || !type.IsClass || type.ContainsGenericParameters || !types.Add(type))
                    throw new ArgumentException("Expected distinct closed packet classes.", nameof(packetTypes));
                ValidateFormatter(type);
            }
            lock (Gate)
            {
                if (LegacyReservations.ContainsKey(OwnerGuid))
                    throw new InvalidOperationException("Legacy packet reservations already attempted for " + OwnerGuid + ".");
                foreach (var registration in Registrations.Keys)
                    if (registration.Item1 == OwnerGuid)
                        throw new InvalidOperationException("Reserve legacy packet types before creating channels for " + OwnerGuid + ".");
                LegacyReservations.Add(OwnerGuid, null);
                foreach (var type in ordered)
                    try { ReserveLegacyMethod.MakeGenericMethod(type).Invoke(null, null); }
                    catch (TargetInvocationException error)
                    {
                        throw new InvalidOperationException($"Cannot reserve legacy packet {OwnerGuid}/{type.FullName}.", error.InnerException ?? error);
                    }
                LegacyReservations[OwnerGuid] = types;
            }
        }

        private static void ReserveLegacy<T>() where T : class => GameNetworkAPI.Instance.GetPacketEventFor<T>();

        /// <summary>Registers an order-independent Steam channel with an explicitly versioned MessagePack format.</summary>
        public StableMessageChannel<T> RegisterStableMessage<T>(string registrationId, ushort protocolVersion,
            Action<NetworkMessage<T>> receive, MessageChannelOptions<T> options = null) where T : class
        {
            if (receive == null) throw new ArgumentNullException(nameof(receive));
            options = options ?? new MessageChannelOptions<T>();
            if (options.MaximumBodyBytes < 1) throw new ArgumentOutOfRangeException(nameof(options.MaximumBodyBytes));
            return new StableMessageChannel<T>(StableKey<T>(registrationId, StablePacketTransport.Message, protocolVersion),
                OwnerGuid, registrationId, receive, options);
        }

        /// <summary>Registers an order-independent synchronous Chore channel using the audited native backend.</summary>
        public StableChoreChannel<T> RegisterStableChore<T>(string registrationId, ushort protocolVersion,
            Action<T> execute, ChoreChannelOptions<T> options = null) where T : class
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));
            options = options ?? new ChoreChannelOptions<T>();
            return new StableChoreChannel<T>(StableKey<T>(registrationId, StablePacketTransport.Chore, protocolVersion),
                OwnerGuid, registrationId, execute, options);
        }

        /// <summary>Registers an order-independent Chore channel with execution-time native issuer evidence.</summary>
        public StableAuthenticatedChoreChannel<T> RegisterStableAuthenticatedChore<T>(string registrationId,
            ushort protocolVersion, Action<AuthenticatedChoreMessage<T>> execute,
            AuthenticatedChoreChannelOptions<T> options = null) where T : class
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));
            options = options ?? new AuthenticatedChoreChannelOptions<T>();
            return new StableAuthenticatedChoreChannel<T>(
                StableKey<T>(registrationId, StablePacketTransport.AuthenticatedChore, protocolVersion),
                OwnerGuid, registrationId, execute, options);
        }

        /// <summary>Processes stable Steam control messages in the parked multiplayer transition between lobbies.</summary>
        /// <remarks>Use only from the Unity-thread transition owner after it has verified the parked state.
        /// Ordinary lobby and game receive pumps own the Steam channel at all other times.</remarks>
        public int DrainParkedStableMessages() => ParkedStableMessagePump.Drain();

        private StablePacketKey StableKey<T>(string id, StablePacketTransport transport, ushort version) where T : class
        {
            RequireRegistrationThread();
            ValidateFormatter(typeof(T));
            return new StablePacketKey(OwnerGuid, id, transport, version);
        }

        /// <summary>Posts copied presentation work from a Chore/native callback to Unity without blocking or an inline fallback.</summary>
        /// <remarks>Capture immutable values first; never post simulation mutation or live native pointers. False means no dispatcher is available. Posted failures are isolated.</remarks>
        public bool TryPostPresentation(Action presentation) => Internal.UnityMainThreadDispatch.TryEnqueue(presentation);

        /// <summary>Registers synchronous gameplay execution through the existing Extender Chore pipeline.</summary>
        /// <remarks>
        /// Execute and Validate run synchronously in the simulation context, including on the sender.
        /// Never dispatch gameplay to Unity or read local selection there. Resolve stable IDs and desired
        /// states from the packet. A missing Steam sender classifies this dedicated packet type as Chore;
        /// it is not authenticated player identity. The consumer still owns authorization and determinism.
        /// No replay, acknowledgement, rollback, automatic deduplication or retry is performed.
        /// </remarks>
        public ChoreChannel<T> RegisterChore<T>(string registrationId, Action<T> execute,
            ChoreChannelOptions<T> options = null) where T : class
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));
            options = options ?? new ChoreChannelOptions<T>();
            if (options.MaximumPayloadBytes < 2 || options.MaximumPayloadBytes > ChoreTransport.MaximumPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(options.MaximumPayloadBytes));
            return Register(registrationId, "chore", () => new ChoreChannel<T>(OwnerGuid, registrationId, execute, options));
        }

        /// <summary>Registers a Chore-only channel with an issuer verified from the executing native slot.</summary>
        /// <remarks>Separate from RegisterChore, with which it shares the duplicate-packet-type guard. The hash-bound native reader must be ready for delivery; callers still own session, authority and deterministic validation.</remarks>
        public AuthenticatedChoreChannel<T> RegisterAuthenticatedChore<T>(string registrationId,
            Action<AuthenticatedChoreMessage<T>> execute, AuthenticatedChoreChannelOptions<T> options = null) where T : class
        {
            if (execute == null) throw new ArgumentNullException(nameof(execute));
            options = options ?? new AuthenticatedChoreChannelOptions<T>();
            if (options.MaximumPayloadBytes < 2 || options.MaximumPayloadBytes > ChoreTransport.MaximumPayloadBytes)
                throw new ArgumentOutOfRangeException(nameof(options.MaximumPayloadBytes));
            return Register(registrationId, "chore", () => new AuthenticatedChoreChannel<T>(OwnerGuid, registrationId, execute, options));
        }

        /// <summary>Registers copied, sender-aware control-plane messages with FIFO Unity-thread processing.</summary>
        /// <remarks>
        /// Snapshot is the only consumer callback on the raw receive thread and must only deep-copy the
        /// supplied payload. Default snapshotting uses the packet's explicit MessagePack formatter.
        /// IsEnabled, Validate and receive run after dispatch; revalidate session/generation, sender authority
        /// and roster then. Packets without a verified Steam sender are rejected. No inline or foreign-thread
        /// fallback is used when the Unity dispatcher is absent. Gameplay mutations belong in RegisterChore.
        /// </remarks>
        public MessageChannel<T> RegisterMessage<T>(string registrationId, Action<NetworkMessage<T>> receive,
            MessageChannelOptions<T> options = null) where T : class
        {
            if (receive == null) throw new ArgumentNullException(nameof(receive));
            options = options ?? new MessageChannelOptions<T>();
            if (options.MaximumBodyBytes < 1) throw new ArgumentOutOfRangeException(nameof(options.MaximumBodyBytes));
            return Register(registrationId, "message", () => new MessageChannel<T>(OwnerGuid, registrationId, receive, options));
        }

        private TChannel Register<TChannel>(string id, string kind, Func<TChannel> create)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A stable registration ID is required.", nameof(id));
            RequireRegistrationThread();
            Type packetType = typeof(TChannel).GenericTypeArguments[0];
            ValidateFormatter(packetType);
            var key = Tuple.Create(OwnerGuid, id);
            var packetKind = Tuple.Create(packetType, kind);
            lock (Gate)
            {
                if (LegacyReservations.TryGetValue(OwnerGuid, out var declared) && (declared == null || !declared.Contains(packetType)))
                    throw new InvalidOperationException($"Legacy packet {OwnerGuid}/{packetType.FullName} was not reserved.");
                if (Registrations.ContainsKey(key)) throw new InvalidOperationException("Network registration already exists: " + OwnerGuid + "/" + id);
                // Two independent simulation handlers for one packet type would apply it twice.
                // A deliberate mixed protocol may register one Chore and one message channel for that type.
                if (PacketKinds.Contains(packetKind)) throw new InvalidOperationException("Packet type already has a " + kind + " channel.");
                TChannel channel = create();
                Registrations.Add(key, channel);
                PacketKinds.Add(packetKind);
                return channel;
            }
        }

        private static void RequireRegistrationThread()
        {
            if (!Internal.UnityMainThreadDispatch.IsMainThread)
                throw new InvalidOperationException("Network registration requires the initialized Unity main thread.");
        }

        private static void ValidateFormatter(Type packetType)
        {
            if (!Attribute.IsDefined(packetType, typeof(MessagePackFormatterAttribute)))
                throw new ArgumentException("Packet types require an explicit [MessagePackFormatter]: " + packetType.FullName);
        }
    }
}
