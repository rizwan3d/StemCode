using StemCode.Application.Abstractions;

namespace StemCode.Sdk.Internal;

internal sealed class SdkAgentProfileResolver : IAgentProfileResolver
{
    private readonly IAgentProfileResolver _fallback;
    private readonly IReadOnlyList<IAgentProfile> _profiles;

    public SdkAgentProfileResolver(
        IAgentProfileResolver fallback,
        IReadOnlyList<IAgentProfile> profiles)
    {
        _fallback = fallback;
        _profiles = profiles;
    }

    public IAgentProfile Resolve(string? profileName)
    {
        IAgentProfile? profile = _profiles.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, profileName, StringComparison.OrdinalIgnoreCase));
        return profile ?? _fallback.Resolve(profileName);
    }

    public IReadOnlyList<IAgentProfile> List()
    {
        List<IAgentProfile> result = [.. _profiles];
        HashSet<string> names = new(
            result.Select(static profile => profile.Name),
            StringComparer.OrdinalIgnoreCase);
        result.AddRange(_fallback.List().Where(profile => names.Add(profile.Name)));
        return result;
    }
}
