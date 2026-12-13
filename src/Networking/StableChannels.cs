using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SHCDESE.API;
using SHCDESE.EventAPI;
using SHCDESE.EventAPI.Network;
using Steamworks;

namespace APIShared.Networking
{
    /// <summary>Control-plane channel addressed by owner, registration name and protocol version.</summary>
    /// <remarks>Registration order has no wire meaning. Steam identity is preserved and the receiver runs on Unity.</remarks>
    public sealed class StableMessageChannel<T> where T : class
    {
        private readonly StablePacketKey key;
        private readonly Func<bool> enabled;
        private readonly int limit;
        private readonly Action<string, Exception> report;

        internal StableMessageChannel(StablePacketKey key, string owner, string id,
            Action<NetworkMessage<T>> receive, MessageChannelOptions<T> options)
        {
            this.key = key;
            enabled = options.IsEnabled;
            limit = Math.Min(options.MaximumBodyBytes, StablePacketRuntime.MaximumMessageBodyBytes);
            report = PacketDiagnostics.Create(owner, id, options.Diagnostic);
            var receiver = new PacketReceivePolicy<T>(enabled, report);
            Func<T, T> snapshot = options.Snapshot ?? (packet => packet);
            Func<NetworkMessage<T>, bool> validate = options.Validate;
            StablePacketRuntime.Register(key, (body, sender) =>
            {
                if (!sender.HasValue || sender.Value == 0 || body.Length > limit) return;
                try
                {
                    // This typed object was made from this delivery's private bytes.
                    receiver.Message(GameNetworkAPI.Deserialize<T>(body), sender, snapshot,
                        Internal.UnityMainThreadDispatch.TryEnqueue, validate, receive);
                }
                catch (Exception error) { report("Stable message could not be decoded.", error); }
            }, options.RequiresPeerAgreement);
        }

        /// <summary>Sends to the current game's other peers on the Unity thread.</summary>
        public NetworkSendResult SendToGame(T packet, bool instantMessage = false) =>
            Send(packet, GameNetworkAPI.IsNetworkedEnvironment, frame => GameNetworkAPI.SendPacketToAllEx(frame, instantMessage));

        /// <summary>Sends to one current game slot on the Unity thread.</summary>
        public NetworkSendResult SendToPlayer(T packet, int playerId) =>
            playerId < 1 || playerId > 8
                ? ChoreSendPolicy.Result(NetworkSendStatus.Invalid, "Player ID must be 1..8.")
                : Send(packet, GameNetworkAPI.IsNetworkedEnvironment, frame => GameNetworkAPI.SendPacketToPlayerIdEx(playerId, frame));

        /// <summary>Sends directly to a Steam peer. The caller owns recipient and session authorization.</summary>
        public NetworkSendResult SendToSteamPeer(T packet, ulong steamId) =>
            steamId == 0
                ? ChoreSendPolicy.Result(NetworkSendStatus.Invalid, "Steam ID must be nonzero.")
                : Send(packet, () => true, frame => MessageChannel<T>.SendReliable(new CSteamID(steamId), frame.ToBytes()));

        /// <summary>Sends to active-lobby humans other than the local player.</summary>
        public NetworkSendResult SendToLobby(T packet) =>
            Send(packet, () => Platform_Multiplayer.Instance?.activeLobby?.members != null, frame =>
            {
                byte[] bytes = frame.ToBytes();
                var peers = Platform_Multiplayer.Instance.activeLobby.members
                    .Where(member => member != null && !member.IsSelf() && !member.SkirmishMember && !member.dummyToBeKicked)
                    .Select(member => member.id);
                SendToPeers(peers, peer => MessageChannel<T>.SendReliable(peer, bytes));
            });

        internal static void SendToPeers(IEnumerable<CSteamID> peers, Action<CSteamID> send)
        {
            InvalidOperationException firstFailure = null;
            foreach (CSteamID peer in peers)
            {
                try { send(peer); }
                catch (InvalidOperationException error) { firstFailure = firstFailure ?? error; }
            }
            if (firstFailure != null)
                throw new InvalidOperationException("Reliable lobby broadcast failed for at least one peer.", firstFailure);
        }

        private NetworkSendResult Send(T packet, Func<bool> available, Action<Platform_Multiplayer.MPData> send)
        {
            if (!Internal.UnityMainThreadDispatch.IsMainThread || !StablePacketRuntime.IsReady)
                return ChoreSendPolicy.Result(NetworkSendStatus.Unavailable, "Stable message submission requires the active carrier and Unity thread.");
            byte[] body;
            byte[] encoded;
            try
            {
                if (enabled != null && !enabled()) return ChoreSendPolicy.Result(NetworkSendStatus.Disabled, "Channel is disabled.");
                if (packet == null) return ChoreSendPolicy.Result(NetworkSendStatus.Invalid, "Packet is null.");
                if (!available()) return ChoreSendPolicy.Result(NetworkSendStatus.Unavailable, "Recipient context is unavailable.");
                body = GameNetworkAPI.Serialize(packet);
                if (body == null) return ChoreSendPolicy.Result(NetworkSendStatus.PreparationFailed, "Serializer returned null.");
                if (body.Length > limit) return ChoreSendPolicy.Result(NetworkSendStatus.TooLarge, "Message body exceeds configured limit.", body);
                encoded = StablePacketRuntime.Encode(key, body);
                if (!StablePacketRuntime.FitsOutboundSteamFrame(encoded.Length))
                    return ChoreSendPolicy.Result(NetworkSendStatus.TooLarge, "Framed message exceeds the Steam send limit.", body);
            }
            catch (Exception error) { return ChoreSendPolicy.Result(NetworkSendStatus.PreparationFailed, error.Message); }
            try
            {
                send(new Platform_Multiplayer.MPData
                {
                    packetType = StablePacketRuntime.CarrierPacketId,
                    dataLength = encoded.Length,
                    dataOffset = 0,
                    data = encoded
                });
                return ChoreSendPolicy.Result(NetworkSendStatus.Submitted, string.Empty, body);
            }
            catch (Exception error)
            {
                report("Stable message submission failed.", error);
                return ChoreSendPolicy.Result(NetworkSendStatus.TransportFailed, error.Message, body);
            }
        }
    }

    /// <summary>Order-independent channel for tick-synchronous gameplay.</summary>
    /// <remarks>Submission requires the audited native Chore backend. It never falls back to Steam.</remarks>
    public sealed class StableChoreChannel<T> where T : class
    {
        private readonly StableChoreSubmission<T> submission;

        internal StableChoreChannel(StablePacketKey key, string owner, string id, Action<T> execute, ChoreChannelOptions<T> options)
        {
            var enabled = options.IsEnabled;
            var validate = options.Validate;
            var report = PacketDiagnostics.Create(owner, id, options.Diagnostic);
            submission = new StableChoreSubmission<T>(key, enabled, validate, options.MaximumPayloadBytes, report);
            var receiver = new PacketReceivePolicy<T>(enabled, report);
            StablePacketRuntime.Register(key, (body, sender) =>
            {
                if (sender.HasValue || body.Length > MaximumBodyBytes) return;
                try { receiver.Chore(GameNetworkAPI.Deserialize<T>(body), null, validate, execute); }
                catch (Exception error) { report("Stable Chore could not be decoded.", error); }
            });
        }

        /// <summary>Maximum serialized payload after the channel's wire framing.</summary>
        public int MaximumBodyBytes => submission.MaximumBodyBytes;
        /// <summary>Whether the audited backend and carrier are technically ready on Unity.</summary>
        public bool IsAvailable => submission.IsAvailable;
        /// <summary>Queues one synchronized command without applying it locally in advance.</summary>
        public NetworkSendResult Send(T packet) => submission.Send(packet);
    }

    /// <summary>Order-independent tick-synchronous channel with native issuer evidence.</summary>
    public sealed class StableAuthenticatedChoreChannel<T> where T : class
    {
        private readonly StableChoreSubmission<T> submission;
        private static readonly CaptureAuthenticatedChore CaptureNative = NativeChoreDispatch.TryCapture;

        internal StableAuthenticatedChoreChannel(StablePacketKey key, string owner, string id,
            Action<AuthenticatedChoreMessage<T>> execute, AuthenticatedChoreChannelOptions<T> options)
        {
            var enabled = options.IsEnabled;
            var validate = options.ValidatePayload;
            var authorize = options.ValidateReceive;
            var report = PacketDiagnostics.Create(owner, id, options.Diagnostic);
            submission = new StableChoreSubmission<T>(key, enabled, validate, options.MaximumPayloadBytes, report);
            StablePacketRuntime.Register(key, (body, sender) =>
            {
                const short carrier = StablePacketRuntime.CarrierPacketId;
                if (sender.HasValue || body.Length > MaximumBodyBytes || !CaptureNative(carrier, out _)) return;
                try
                {
                    var packet = GameNetworkAPI.Deserialize<T>(body);
                    var args = new ReceiveCustomPacketEventArgs<T>(EventHookPhase.Post, carrier, packet, null);
                    AuthenticatedChoreDelivery<T>.Receive(args, carrier, CaptureNative, enabled, validate, authorize, execute, report);
                }
                catch (Exception error) { report("Stable authenticated Chore could not be decoded.", error); }
            });
        }

        /// <summary>Maximum serialized payload after the channel's wire framing.</summary>
        public int MaximumBodyBytes => submission.MaximumBodyBytes;
        /// <summary>Whether the audited backend and carrier are technically ready on Unity.</summary>
        public bool IsAvailable => submission.IsAvailable;
        /// <summary>Queues one synchronized command under the verified local identity.</summary>
        public NetworkSendResult Send(T packet) => submission.Send(packet);
    }

    internal sealed class StableChoreSubmission<T> where T : class
    {
        private readonly StablePacketKey key;
        private readonly Func<bool> enabled;
        private readonly Func<T, bool> validate;
        private readonly int limit;
        private readonly Action<string, Exception> report;

        internal StableChoreSubmission(StablePacketKey key, Func<bool> enabled, Func<T, bool> validate,
            int limit, Action<string, Exception> report)
        {
            this.key = key; this.enabled = enabled; this.validate = validate; this.limit = limit; this.report = report;
            MaximumBodyBytes = StablePacketRuntime.GetMaximumChoreBodyBytes(key, limit);
        }

        internal int MaximumBodyBytes { get; }
        internal bool IsAvailable => Internal.UnityMainThreadDispatch.IsMainThread && StablePacketRuntime.IsReady &&
            StablePacketRuntime.IsChoreBackendReady && ChoreTransport.IsAvailable(true);

        internal NetworkSendResult Send(T packet)
        {
            byte[] body;
            byte[] envelope;
            try
            {
                if (!IsAvailable) return ChoreSendPolicy.Result(NetworkSendStatus.Unavailable, "Stable Chore transport is unavailable.");
                if (enabled != null && !enabled()) return ChoreSendPolicy.Result(NetworkSendStatus.Disabled, "Channel is disabled.");
                if (packet == null || validate != null && !validate(packet))
                    return ChoreSendPolicy.Result(NetworkSendStatus.Invalid, "Payload validation rejected the packet.");
                body = GameNetworkAPI.Serialize(packet);
                if (body == null) return ChoreSendPolicy.Result(NetworkSendStatus.PreparationFailed, "Serializer returned null.");
                if (body.Length > MaximumBodyBytes)
                    return ChoreSendPolicy.Result(NetworkSendStatus.TooLarge, "Stable Chore exceeds its remaining body budget.", body);
                envelope = StablePacketRuntime.Encode(key, body);
            }
            catch (Exception error)
            {
                report("Stable Chore preparation failed.", error);
                return ChoreSendPolicy.Result(NetworkSendStatus.PreparationFailed, error.Message);
            }
            NetworkSendResult queued = ChoreSendPolicy.SendSerializedOnce(envelope, StablePacketRuntime.CarrierPacketId,
                IsAvailable, bytes => bytes, NativeChoreTransport.TryQueue, limit);
            if (!queued.Submitted) report(queued.Reason, null);
            return ChoreSendPolicy.Result(queued.Status, queued.Reason, body);
        }
    }

    internal static class ParkedStableMessagePump
    {
        internal static int Drain()
        {
            if (!Internal.UnityMainThreadDispatch.IsMainThread || !StablePacketRuntime.IsReady ||
                Platform_Multiplayer.Instance == null || Platform_Multiplayer.Instance.activeLobby != null) return 0;
            var pointers = new IntPtr[64];
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(2, pointers, pointers.Length);
            int delivered = 0;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var message = Marshal.PtrToStructure<SteamNetworkingMessage_t>(pointers[i]);
                    if (message.m_pData == IntPtr.Zero || message.m_cbSize < 7 || message.m_cbSize > StablePacketRuntime.MaximumParkedFrameBytes) continue;
                    // The transitional pump owns only carrier frames. Steam still supplies the identity.
                    if (unchecked((short)Marshal.ReadInt16(message.m_pData)) != StablePacketRuntime.CarrierPacketId) continue;
                    var bytes = new byte[message.m_cbSize];
                    Marshal.Copy(message.m_pData, bytes, 0, bytes.Length);
                    if (StablePacketRuntime.TryDispatchParkedSteamFrame(bytes, message.m_identityPeer.GetSteamID().m_SteamID))
                        delivered++;
                }
            }
            finally
            {
                for (int i = 0; i < count; i++) SteamNetworkingMessage_t.Release(pointers[i]);
            }
            return delivered;
        }
    }
}
