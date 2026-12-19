namespace HBRAK.Frontier.Ghost.Safety;

public interface ICatalogGuard
{
    CatalogCommand? Find(string name);
    bool ControlAllowed { get; }
    IReadOnlyList<string> Differences { get; }
}
