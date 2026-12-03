using System;
using System.Collections.Generic;
using SHCDESE.API;

namespace APIShared.Presentation
{
    /// <summary>Replaceable lord data sources of <see cref="LordIdentityReader"/> (test seam).</summary>
    internal sealed class LordIdentitySources
    {
        public Func<int, string> CustomLord;
        public Func<int, string> AiLord;
        public Func<int, int> GraphicsType;
        public Func<int, bool> IsAi;
        public Func<int, LordCulture> Culture;

        /// <summary>The live Script Extender sources. Unity main thread only.</summary>
        public static LordIdentitySources Game() => new LordIdentitySources
        {
            CustomLord = p => GameAIManagerAPI.Instance.GetCustomAILordNameByPlayerId(p),
            AiLord = p => GamePlayerManagerAPI.Instance.GetAILord(p).ToString(),
            GraphicsType = p => GameAIManagerAPI.Instance.GetAICArray()[(int)GamePlayerManagerAPI.Instance.GetAILord(p)].lord_gfx_type,
            IsAi = p => GamePlayerManagerAPI.Instance.IsAIPlayer(p),
            Culture = p => LordIdentityReader.CultureOf(LordSkins.TryGetForPlayer(p, out LordSkin skin) ? skin : LordSkin.Unknown)
        };
    }

    /// <summary>
    /// Reads and caches the <see cref="LordIdentity"/> of players; safe to call many times per frame.
    /// <see cref="TryGet"/> returns false when a source fails; it returns true with <see cref="LordCulture.Unknown"/>
    /// when everything but the culture is known (e.g. the lord has not spawned). Consumers must treat Unknown as
    /// "the culture stage does not match". Complete results are cached until <see cref="Clear"/>; incomplete ones
    /// (failure, Unknown culture) are cached for <see cref="RetryFrames"/> frames and then probed again.
    /// Call <see cref="Clear"/> on mission start and end.
    /// </summary>
    internal sealed class LordIdentityReader
    {
        internal const int RetryFrames = 60;

        private struct Entry { public bool Ok; public LordIdentity Who; public int ExpiresAt; public bool Permanent; }

        private readonly LordIdentitySources sources;
        private readonly Action<string> warn;
        private readonly Func<int> now;
        private readonly object gate = new object();
        private readonly Dictionary<int, Entry> cache = new Dictionary<int, Entry>();
        private readonly HashSet<int> warned = new HashSet<int>();

        public LordIdentityReader(LordIdentitySources sources = null, Action<string> warn = null, Func<int> now = null)
        {
            this.sources = sources ?? LordIdentitySources.Game();
            this.warn = warn;
            this.now = now ?? (() => UnityEngine.Time.frameCount);
        }

        public bool TryGet(int playerId, out LordIdentity who)
        {
            if (playerId <= 0 || playerId > GamePlayerManagerAPI.MAX_PLAYERS)
            {
                who = default;
                return false;
            }

            int frame = now();
            lock (gate)
            {
                if (cache.TryGetValue(playerId, out Entry hit) && (hit.Permanent || frame < hit.ExpiresAt))
                {
                    who = hit.Who;
                    return hit.Ok;
                }
            }
            Entry entry;
            try
            {
                bool isAi = sources.IsAi(playerId);
                string custom = sources.CustomLord(playerId) ?? string.Empty;
                string ai = isAi ? sources.AiLord(playerId) ?? string.Empty : string.Empty;
                int type = isAi ? sources.GraphicsType(playerId) : -1;
                LordCulture culture = sources.Culture(playerId);
                entry = new Entry
                {
                    Ok = true,
                    Who = new LordIdentity(custom, ai, type, culture, isAi),
                    Permanent = culture != LordCulture.Unknown,
                    ExpiresAt = frame + RetryFrames
                };
            }
            catch (Exception ex)
            {
                entry = new Entry { Ok = false, ExpiresAt = frame + RetryFrames };
                bool first;
                lock (gate) first = warned.Add(playerId);
                if (first)
                {
                    try { warn?.Invoke("Lord identity of player " + playerId + " unavailable: " + ex.Message); } catch { }
                }
            }
            lock (gate) cache[playerId] = entry;
            who = entry.Who;
            return entry.Ok;
        }

        /// <summary>Forgets cached identities and warnings (mission start and end).</summary>
        public void Clear()
        {
            lock (gate) { cache.Clear(); warned.Clear(); }
        }

        internal static LordCulture CultureOf(LordSkin skin)
        {
            switch (skin)
            {
                case LordSkin.Crusader:
                case LordSkin.Scribe:
                case LordSkin.CrusaderFemale:
                case LordSkin.Bessy:
                    return LordCulture.European;
                case LordSkin.Arabic:
                case LordSkin.Bedouin:
                case LordSkin.ArabicFemale:
                case LordSkin.BedouinFemale:
                    return LordCulture.NonEuropean;
                default:
                    return LordCulture.Unknown;
            }
        }
    }
}
