using System.Text.Json;
using SPTushonka.NativeCompatibility;
using SPTushonka.PrePatch.Loader;

namespace Doorstop;

internal static class AdapterFactory
{
    public static (nint Entry,IDisposable Lease) Build(nint module,JsonElement plan)
    {
        int wrapper=plan.GetProperty("wrapperRva").GetInt32();
        OwnedNativeAdapters adapter;
        switch(plan.GetProperty("kind").GetString())
        {
            case "Accessor":
                adapter=OwnedNativeAdapters.CreateLeafFunction(module,
                    AccessorGuard.Build(Convert.FromHexString(plan.GetProperty("stubHex").GetString()!)));
                break;
            case "PassThrough":
                adapter=OwnedNativeAdapters.CreateRelocatedLeaf(module,module+wrapper,
                    Convert.FromHexString(plan.GetProperty("stubHex").GetString()!));
                break;
            case "InPlace":
                var patches=plan.GetProperty("writes").EnumerateArray().ToDictionary(
                    w=>checked(w.GetProperty("rva").GetInt32()-wrapper),
                    w=>Convert.FromHexString(w.GetProperty("bytes").GetString()!));
                adapter=OwnedNativeAdapters.CloneFunction(module,module+wrapper,patches);
                break;
            default: throw new InvalidOperationException("Unrecognized adapter plan");
        }
        return(adapter.EntryPoint,adapter);
    }
}
