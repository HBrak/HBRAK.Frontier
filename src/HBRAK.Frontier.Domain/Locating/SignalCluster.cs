namespace HBRAK.Frontier.Domain.Locating;

/// <summary>A signature of list_signatures: where it is (centre), how many signals, how blurred (radius) and how far from the ship.</summary>
public sealed record SignalCluster(Vec3 Centre, int Count, double RadiusM, double DistanceM);
