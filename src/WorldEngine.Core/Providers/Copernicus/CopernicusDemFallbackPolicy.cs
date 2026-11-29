using System;
using System.Net;
using WorldEngine.Core.Providers.Networking;

namespace WorldEngine.Core.Providers.Copernicus
{
    /// <summary>
    /// Checkpoint 11B fallback is deliberately narrow: a GLO-30 public-object
    /// 404 means that public-subset tile is absent, so the entire AOI is rebuilt
    /// from GLO-90. Transient/network/auth/server failures are not interpreted as
    /// evidence that GLO-30 coverage is absent, and mixed-resolution AOIs are
    /// never assembled.
    /// </summary>
    public static class CopernicusDemFallbackPolicy
    {
        public static bool ShouldFallbackWholePlanFromGlo30(AcquisitionResult result)
        {
            if(result==null)throw new ArgumentNullException(nameof(result));
            return !result.Success && result.StatusCode==HttpStatusCode.NotFound;
        }
    }
}
