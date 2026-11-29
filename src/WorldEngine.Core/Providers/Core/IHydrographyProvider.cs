namespace WorldEngine.Core.Providers.Core
{
    /// <summary>
    /// Neutral game-independent discovery contract for providers that can supply
    /// real-world hydrography. Provider-specific acquisition remains on the
    /// concrete adapter; this contract never exposes CS2 realization types.
    /// </summary>
    public interface IHydrographyProvider
    {
        ProviderDescriptor Descriptor { get; }
    }
}
