using HBRAK.Frontier.Domain;
using HBRAK.Frontier.Domain.Locating;

namespace HBRAK.Frontier.Automation.Places;

public interface ISurroundingsScanner
{
    Task<Surroundings> ScanAsync(WorldSnapshot w, CancellationToken ct);
}
