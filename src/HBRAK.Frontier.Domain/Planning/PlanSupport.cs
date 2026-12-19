using System.Globalization;
using System.Runtime.CompilerServices;

namespace HBRAK.Frontier.Domain.Planning;

internal static class Fmt
{
    public static string N(double v)
    {
        v = Math.Round(v, 2, MidpointRounding.AwayFromZero);
        if (v == 0) v = 0;
        return v.ToString("0.##", CultureInfo.InvariantCulture);
    }

    public static string Unit(MaterialUnit u) => u == MaterialUnit.Kg ? "kg" : "units";

    public static string List(IReadOnlyList<string> parts)
    {
        if (parts.Count == 0) return string.Empty;
        if (parts.Count == 1) return parts[0];
        return string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
    }
}

internal sealed class RIn
{
    public int Index;
    public int TypeId;                 // 0 = trait input
    public int[] Cands = [];
    public double PerRun;
    public double? PerRunM3;
    public MaterialUnit Unit;
    public Dictionary<int, double>? Fit;       // C8: type -> sum of the fitting stacks of that type; null = not read
    public bool IsTrait => TypeId == 0;
}

internal sealed class RInfo
{
    public Recipe R = null!;
    public RIn[] Inputs = [];
    public (int Type, double Qty)[] Outputs = [];
    public long[] Facilities = [];
    public int Id => R.RecipeId;
}

internal sealed class Need
{
    public bool IsTrait;
    public int TypeId;
    public int[] Candidates = [];
    public double Quantity;            // kg/units, or m3 when IsVolume (trait or fixed resolved later)
    public bool IsVolume;
    public MaterialUnit Unit;
    public int[] ForTypes = [];
    public int Depth;
    public int ConsumerUse = -1;
    public int InputIndex;
    public int ConsumerRecipeId;
    public double MinF = 1;
    public bool First;
    public int ConsumerOut;            // C8: the output of the consuming recipe that this need was started for (yield factors are per output)
    public double PerRun;              // C8: trait need: kg (or m3 when IsVolume) per run
    public double Runs;                // C8: trait need: runs this need covers
    public int[] Exclude = [];         // C8: trait need: materials already given a share of the runs
    public Dictionary<int, double>? Fit;   // C8: trait need: fitting stacks, null = not read
    public double? FitLimit;           // C8: type need from a quality input: the fitting quantity of this type
    public (int Recipe, int Input, int Type) FitKey;
}

internal sealed class NeedNode(Need need, NeedNode? next)
{
    public readonly Need Need = need;
    public readonly NeedNode? Next = next;
}

internal sealed class UseNode(int id, RInfo recipe, double f, double runs, int parent, int goalOrder, Dictionary<int, double> outF, UseNode? next)
{
    public readonly int Id = id;
    public readonly RInfo Recipe = recipe;
    public readonly double F = f;
    public readonly Dictionary<int, double> OutF = outF;   // C8: credited yield factor per output type
    public readonly double Runs = runs;
    public readonly int Parent = parent;
    public readonly int GoalOrder = goalOrder;
    public readonly UseNode? Next = next;
}

internal sealed class ChoiceNode(int use, int inputIndex, int typeId, double qty, ChoiceNode? next)
{
    public readonly int Use = use;
    public readonly int InputIndex = inputIndex;
    public readonly int TypeId = typeId;
    public readonly double Qty = qty;
    public readonly ChoiceNode? Next = next;
}

internal sealed class RawNode(int typeId, double qty, MaterialUnit unit, bool source, RawNode? next)
{
    public readonly int TypeId = typeId;
    public readonly double Qty = qty;
    public readonly MaterialUnit Unit = unit;
    public readonly bool Source = source;
    public readonly RawNode? Next = next;
}

internal sealed class ConsumeNode(int typeId, double qty, ConsumeNode? next)
{
    public readonly int TypeId = typeId;
    public readonly double Qty = qty;
    public readonly ConsumeNode? Next = next;
}

internal sealed class SState
{
    public NeedNode? Needs;
    public Dictionary<int, double> Ledger = new();
    public UseNode? Uses;
    public ChoiceNode? Choices;
    public RawNode? Raws;
    public ConsumeNode? Consumes;
    public Dictionary<(int Recipe, int Input, int Type), double> FitUsed = new();
    public int[] Ids = [];
    public double RawNo, RawSrc, Seconds;
    public int Recipes;
    public int UseCount;
    public long Seq;
    public double Waste;

    public SState Copy() => new()
    {
        Needs = Needs, Ledger = Ledger, Uses = Uses, Choices = Choices, Raws = Raws, Consumes = Consumes, FitUsed = FitUsed, Ids = Ids,
        RawNo = RawNo, RawSrc = RawSrc, Seconds = Seconds, Recipes = Recipes, UseCount = UseCount,
    };
}

internal static class Cost
{
    public static double R(double v) => Math.Round(v, 6);

    public static int Cmp12(SState a, SState b)
    {
        int c = R(a.RawNo).CompareTo(R(b.RawNo));
        return c != 0 ? c : R(a.RawSrc).CompareTo(R(b.RawSrc));
    }

    public static int CmpIds(int[] a, int[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            int c = a[i].CompareTo(b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int CmpQueue(SState a, SState b)
    {
        int c = Cmp12(a, b);
        if (c != 0) return c;
        c = R(a.Seconds).CompareTo(R(b.Seconds));
        if (c != 0) return c;
        c = a.Recipes.CompareTo(b.Recipes);
        if (c != 0) return c;
        c = CmpIds(a.Ids, b.Ids);
        return c != 0 ? c : a.Seq.CompareTo(b.Seq);
    }

    public static int CmpFinal(SState a, SState b)
    {
        int c = Cmp12(a, b);
        if (c != 0) return c;
        c = R(a.Waste).CompareTo(R(b.Waste));
        if (c != 0) return c;
        c = R(a.Seconds).CompareTo(R(b.Seconds));
        if (c != 0) return c;
        c = a.Recipes.CompareTo(b.Recipes);
        if (c != 0) return c;
        c = CmpIds(a.Ids, b.Ids);
        return c != 0 ? c : a.Seq.CompareTo(b.Seq);
    }
}

internal sealed class StateComparer : IComparer<SState>
{
    public int Compare(SState? x, SState? y) => Cost.CmpQueue(x!, y!);
}
