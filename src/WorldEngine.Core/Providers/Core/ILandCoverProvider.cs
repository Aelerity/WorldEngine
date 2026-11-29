namespace WorldEngine.Core.Providers.Core
{
    /// <summary>
    /// Neutral game-independent discovery contract for providers that can supply
    /// land-cover or vegetation evidence. Concrete live acquisition is optional;
    /// this contract never exposes CS2 realization types.
    /// </summary>
    public interface ILandCoverProvider
    {
        ProviderDescriptor Descriptor { get; }
    }
}
