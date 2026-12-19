using HBRAK.Frontier.Domain;

namespace HBRAK.Frontier.Automation.World;

public interface IVolumeBook
{
    IReadOnlyDictionary<int, double> PerUnit { get; }

    /// <summary>Learns m3 per unit (or per kg) from stacks whose Volume is the stack total.</summary>
    void Learn(IReadOnlyList<CargoStack> cargo, IReadOnlyList<CargoContainer> containers);

    /// <summary>Warnings produced by Learn since the last call (for example a changed value). Cleared by reading.</summary>
    IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();
}
