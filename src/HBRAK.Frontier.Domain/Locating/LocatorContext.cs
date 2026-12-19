namespace HBRAK.Frontier.Domain.Locating;

/// <summary>Facts the pure locator cannot get from the snapshot: what the store learned and what the user said this session.</summary>
/// <param name="RockOres">Rock type id -> ore type id, from the places store. Missing: only the measured starting names are known.</param>
/// <param name="SessionApproved">Place ids the user answered yes to this session (mode approved only).</param>
/// <param name="Home">Spec 23 A6: the base, else travel.home, else the last safe resting place. Null = unknown.</param>
/// <param name="Busy">Place ids marked Busy in the last hour (a piloted ship was seen there).</param>
/// <param name="SafePlaces">Place ids with a safe visit in the last hour: preferred in rules mode.</param>
public sealed record LocatorContext(IReadOnlyDictionary<int, int>? RockOres = null, IReadOnlySet<string>? SessionApproved = null, Vec3? Home = null,
    IReadOnlySet<string>? Busy = null, IReadOnlySet<string>? SafePlaces = null);
