using System;
using APIShared.Internal;
using SHCDESE.API.LowLevel;

namespace APIShared
{
    internal sealed class SharedNativeEndpoint<TNative, TRequest, TResult> where TNative : Delegate
    {
        private readonly StartupDemandEntry<TNative> owner;
        internal readonly NativeCallEntry<TRequest, TResult> Entry;

        internal SharedNativeEndpoint(string name, int rva, int displaced, string bytes,
            TNative callback, Func<TNative, TRequest, TResult> call)
        {
            owner = new StartupDemandEntry<TNative>(name, ApiSharedRuntime.SupportedHash, rva, displaced,
                NativeInlineStub.Hex(bytes), callback, flag => new NativeDemandBridge(callback, flag));
            Entry = new NativeCallEntry<TRequest, TResult>(name, owner.EnsureInstalled, owner.SetDemand,
                request => call(owner.Original, request), owner.CheckIntegrity);
        }

        internal void Initialize(CrusaderLibraryLoadContext context, string hash) => owner.Initialize(context, hash);
    }
}
