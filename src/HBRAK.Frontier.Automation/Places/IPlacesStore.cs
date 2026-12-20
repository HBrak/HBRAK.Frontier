using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Automation.Places;

/// <summary>Places the app has seen or mined at. It holds no approval: only the user's config approves a place.</summary>
public interface IPlacesStore
{
    IReadOnlyList<PlaceRecord> All { get; }
    void RecordScan(Surroundings s);
    void RecordMined(string placeId, string ore, double units, double beamSeconds);
    void RecordThreat(string placeId);
    void RecordDepleted(string placeId);

    // C3
    IReadOnlyList<ThreatSpot> Threats { get; }
    void RecordThreatSpot(ThreatSpot t);

    /// <summary>Rock type id -> ore type id: the measured starting values plus what was mined. <paramref name="units"/> is the units of one chunk (the largest seen is kept).</summary>
    void RecordRock(int rockTypeId, int oreTypeId, double units);
    int? OreOfRock(int rockTypeId);
    /// <summary>The whole rock -> ore map, for <see cref="LocatorContext"/>.</summary>
    IReadOnlyDictionary<int, int> RockOres { get; }
    double? ChunkUnits(int rockTypeId);

    void RecordQuiet(int system, Vec3 at, bool quiet);
    IReadOnlyList<QuietSite> QuietSites { get; }

    // spec 23: leads, visits, busy marks, rings, the last safe resting place
    IReadOnlyList<Lead> Leads { get; }
    /// <summary>Same id, or same system and kind within 50 km: updated (first seen kept), else added.</summary>
    void RecordLead(Lead l);
    IReadOnlyList<LeadVisit> Visits { get; }
    void RecordVisit(string leadId, bool safe, bool attacked);
    DateTimeOffset? LastVisit(string leadId);
    /// <summary>A piloted ship was seen there: not a candidate for 1 h.</summary>
    void MarkBusy(string placeId);
    bool IsBusy(string placeId, DateTimeOffset now);
    /// <summary>The ship overheated here and found no shade: nothing within <see cref="HotSpotM"/> is a candidate for 12 h.</summary>
    void MarkHot(int solarSystemId, Vec3 at) { }
    bool IsHot(int solarSystemId, Vec3 at, DateTimeOffset now) => false;
    const double HotSpotM = 5_000_000;
    /// <summary>Current ring (index into <see cref="Rings.Limits"/>) per wanted set; wantedKey = ore names sorted and joined with '|'. Default 0.</summary>
    int Ring(string wantedKey);
    void SetRing(string wantedKey, int ring);
    RestSpot? LastSafeRest { get; }
    void RecordSafeRest(int solarSystemId, Vec3 position);
}
