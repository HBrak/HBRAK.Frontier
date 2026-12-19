namespace HBRAK.Frontier.Automation.World;

public interface ITypeNameBook
{
    IReadOnlyDictionary<int, string> Names { get; }
    void Remember(IReadOnlyDictionary<int, string> names);
}
