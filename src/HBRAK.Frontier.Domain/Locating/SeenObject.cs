namespace HBRAK.Frontier.Domain.Locating;

/// <summary>Something in sight. For entries of Surroundings.Sites, BallId holds the cast target_id.</summary>
public sealed record SeenObject(long BallId, int? TypeId, string TypeName, string Kind, double? DistanceM)
{
    /// <summary>C3: group_name where the read has one (a rock is group "Asteroid", salvage debris is not). Empty = not read.</summary>
    public string Group { get; init; } = "";

    /// <summary>C3: owner_id where the read has one. 500021 is the NPC owner of every natural rock.</summary>
    public long? OwnerId { get; init; }
}
