using System.Globalization;
using HBRAK.Frontier.Domain.Planning;
using System.Text;

namespace HBRAK.Frontier.Domain.Progression;

public static class TierEngine
{
    private static readonly TimeSpan LossConfirm = TimeSpan.FromSeconds(10);
    private const string ShipKey = "$ship:";
    private const string PowerOff = "main power is off";
    private const double PartBatch = 300, BringBatch = 6;
    public const string FoundBaseId = "base-found";
    public const string VisitBaseId = "base-visit";

    /// <summary>Why the ship should go to its base: the base still hangs on the ship, a module for it is aboard, or the hold is tight and the base is beside the ship. Null = no reason.</summary>
    private static (string Why, int? Module)? VisitReason(TierConfig tier, WorldSnapshot w, IReadOnlyDictionary<int, double> wanted)
    {
        if (KnownBase(w) is not { Position: { } at } b || b.Aboard) return null;
        if (b.Join) return ("Attach the base to the ship and keep it.", null);
        // in batches: one trip and one merge for each of 20 Blisters would take all day
        var bring = BaseWishes(tier, b).Where(m => m.Item.TypeId is int t && w.Cargo.Where(c => c.TypeId == t).Sum(c => c.Quantity) is > 0 and var aboard
            && aboard >= Math.Min(BringBatch, m.Count - b.Modules.Count(x => x.TypeId == t))).Select(m => m.Item).FirstOrDefault();
        if (w.Sections.Any(s => b.Sections.Any(x => x.SectionId == s.SectionId))) return ("Finish the work at the base and detach it again.", bring?.TypeId);
        if (b.StrayAt is null && b.HandOver is { } give && w.Sections.FirstOrDefault(s => s.SectionId == give && !s.Root) is { } whole) return ($"Leave the {whole.TypeName} with all that is in it at the base.", null);
        if (b.StrayAt is not null) return ("Bring the base back to its hidden place.", null);
        if (bring is not null) return ($"Bring 1 x {bring.Name} to the base and fit it there.", bring.TypeId);
        if (w.Ship.Position is not { } here) return null;
        double away = Math.Sqrt(Math.Pow(here.X - at.X, 2) + Math.Pow(here.Y - at.Y, 2) + Math.Pow(here.Z - at.Z, 2));
        double free = w.Containers.Where(c => !c.Dedicated).Sum(c => Math.Max(0, c.Free));
        bool near = away < 100_000;
        // also from afar: the next section needs the connector this one takes. One small module in it is moved out during the visit
        if (w.Sections.FirstOrDefault(s => !s.Root && b.TakeOver.Contains(s.TypeId) && w.Modules.Count(m => m.Placement?.SectionId == s.SectionId) <= 1) is { } leave)
            return ($"Leave the {leave.TypeName} at the base.", null);
        // a visit costs minutes and what is in the base's tank: not again and again for a short job
        if (near && w.TakenAt - b.SeenAt > TimeSpan.FromMinutes(2) && b.Modules.Any(m => m.Name == "Anchor" && !m.Online)) return ("Switch the base's Anchor on.", null);
        if (near && b.WorkingSince is { } since && w.TakenAt > since + TimeSpan.FromMinutes(30) && w.TakenAt > (b.ReadyAt ?? since)) return ("See what the base has produced.", null);
        var moves = Stores.Exchange(w.Cargo, b.Cargo, free, wanted);
        double store = Stores.Volume(moves, true), room = BaseRoomM3(b);
        if (near && moves.Any(m => !m.ToBase)) return ("Fetch parts and metal from the base.", null);
        return Math.Min(store, room) >= (near ? 3 : 8) ? ("Store parts and metal in the base to make room in the hold.", null) : null;
    }

    /// <summary>Free room in the base, from its containers as last seen: 12.3 m3 each.</summary>
    private static double BaseRoomM3(RememberedAssembly b) => Math.Max(0, 12.3 * b.Modules.Count(m => m.Name is "Cargo Container" or "Cargo Blister") - b.Cargo.Sum(c => c.Volume));

    private static RememberedAssembly? KnownBase(WorldSnapshot w) =>
        w.OtherAssemblies.Where(a => a.Role == "base" && a.SolarSystemId == w.Ship.SolarSystemId && a.Status != AssetStatus.Missing).OrderByDescending(a => a.Home).FirstOrDefault();

    /// <summary>The "in" modules of the ship's blueprint that belong in a section of the base and are not there yet.</summary>
    private static IEnumerable<ModuleWish> BaseWishes(TierConfig tier, RememberedAssembly b) =>
        tier.Blueprints.Where(p => p.Role == "ship").SelectMany(p => p.Modules).Where(m => m.In is { TypeId: int s } && b.Sections.Any(x => x.TypeId == s)
            && m.Item.TypeId is int t && !b.NoRoomFor.Contains(t) && b.Modules.Count(x => x.TypeId == t) < m.Count);
    /// <summary>The app's own work, never a question for the user (2026-12-19: "what does it need from me").</summary>
    public const string BaseNotFittedOut = "the base section is not fitted out yet";
    private const string LaterMilestone = "handled after milestone M7";

    public static TierResult Evaluate(TierInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var w = input.World;
        var tiers = input.Config.Tiers;
        var now = w.TakenAt;
        var ctx = new ConditionContext(input.Places, input.QuietSites, input.Config.Safety.ThreatClearanceM) { QuietRecords = input.QuietRecords };
        var empty = new Dictionary<string, DateTimeOffset>();
        if (tiers.Count == 0)
            return new TierResult("", null, input.CurrentTierId, "no tiers are configured", [], [], [], new TierLimits(null, null, null), [], [], empty);

        // memory kept in LossSince: tier id -> first time a keep check was seen False; "$ship:<id>" remembers the ship
        var loss = new Dictionary<string, DateTimeOffset>(input.LossSince, StringComparer.Ordinal);
        string shipKey = ShipKey + w.Ship.ShipItemId.ToString(CultureInfo.InvariantCulture);
        string? returnTo = input.ReturnTo;
        var oldShips = loss.Keys.Where(k => k.StartsWith(ShipKey, StringComparison.Ordinal)).ToList();
        if (oldShips.Count > 0 && !oldShips.Contains(shipKey, StringComparer.Ordinal))
        {
            returnTo = null;
            loss.Clear();
        }
        foreach (var k in oldShips) loss.Remove(k);
        var sinceIn = new Dictionary<string, DateTimeOffset>(loss, StringComparer.Ordinal);

        int n = tiers.Count;
        var keepCache = new List<ConditionResult>?[n];
        List<ConditionResult> Keep(int i) => keepCache[i] ??= tiers[i].Keep.Select(c => EvalCondition(c, w, input.Config, ctx)).ToList();
        bool KeepAllTrue(int i) => Keep(i).All(r => r.Truth == Truth.True);
        bool KeepFalse(int i) => Keep(i).Any(r => r.Truth == Truth.False);
        bool MilestoneMet(int i) => tiers[i].Milestone.Count > 0 && tiers[i].Milestone.All(c => EvalCondition(c, w, input.Config, ctx).Truth == Truth.True);
        bool CanAdvance(int i) => MilestoneMet(i) && !tiers[i].Errands.Any(e => ErrandOpen(tiers[i], e, input, ctx));
        int IndexOf(string? id) { if (id == null) return -1; for (int i = 0; i < n; i++) if (tiers[i].Id == id) return i; return -1; }

        int idx = IndexOf(input.CurrentTierId);
        string reason;
        if (idx < 0)
        {
            // the unbroken run of tiers, from the first tier on, whose keep checks all hold
            int last = -1;
            while (last + 1 < n && KeepAllTrue(last + 1)) last++;
            if (last < 0) { idx = 0; reason = $"Start: the keep checks of the first tier do not hold, so tier {tiers[0].Id}."; }
            else
            {
                idx = last;
                reason = $"Start: the keep checks hold up to tier {tiers[last].Id}.";
                if (CanAdvance(last) && last + 1 < n) { idx = last + 1; reason += $" Its milestone is met and no errand is open, so tier {tiers[idx].Id}."; }
            }
            returnTo = null;
            loss.Clear();
        }
        else
        {
            int retIdx = IndexOf(returnTo);
            if (returnTo != null && retIdx < 0) returnTo = null;

            // track lost capabilities of earlier tiers
            for (int i = 0; i < n; i++)
            {
                string id = tiers[i].Id;
                if (i < idx && KeepFalse(i)) { if (!loss.ContainsKey(id)) loss[id] = now; }
                else loss.Remove(id);
            }
            int fall = -1;
            for (int i = 0; i < idx && fall < 0; i++)
                if (KeepFalse(i) && sinceIn.TryGetValue(tiers[i].Id, out var since) && now - since >= LossConfirm) fall = i;

            if (fall >= 0)
            {
                string from = tiers[idx].Id;
                var lost = Keep(fall).First(r => r.Truth == Truth.False);
                returnTo ??= from;
                reason = $"Fell back from tier {from} to {tiers[fall].Id}: keep check '{lost.Condition.Check}' has been False for {LossConfirm.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s or more ({lost.Detail}).";
                idx = fall;
                for (int i = idx; i < n; i++) loss.Remove(tiers[i].Id);
            }
            else if (retIdx > idx && Enumerable.Range(0, retIdx).All(KeepAllTrue))
            {
                reason = $"Back to tier {tiers[retIdx].Id}: the keep checks of the tiers before it hold again.";
                idx = retIdx;
                returnTo = null;
            }
            else if (CanAdvance(idx) && idx + 1 < n)
            {
                reason = $"The milestone of tier {tiers[idx].Id} is met: moving to {tiers[idx + 1].Id}.";
                idx++;
            }
            else reason = $"Staying in tier {tiers[idx].Id}.";
            if (returnTo != null && IndexOf(returnTo) <= idx) returnTo = null;
        }

        var tier = tiers[idx];
        loss[shipKey] = now;
        var enter = tier.Enter.Select(c => EvalCondition(c, w, input.Config, ctx)).ToList();
        var milestone = tier.Milestone.Select(c => EvalCondition(c, w, input.Config, ctx)).ToList();
        bool enterMet = enter.All(r => r.Truth == Truth.True);

        var needs = new List<BuildNeed>();
        var requests = new List<UserRequest>();
        var buildGoals = new List<GoalConfig>();
        if (enterMet) BuildNeeds(tier, input, ctx, needs, buildGoals, requests);
        else requests.Add(new UserRequest("tier-" + tier.Id + "-enter", tier.Help.Length > 0 ? tier.Help : $"Meet the entry conditions of tier {tier.Id}.", tier.Enter));

        bool anythingToDo = needs.Count > 0 || buildGoals.Count > 0 || (enterMet && tier.Stock.Count > 0);
        if (enterMet && !anythingToDo && tier.Milestone.Count > 0 && milestone.Any(r => r.Truth != Truth.True) && tier.Help.Length > 0)
            requests.Add(new UserRequest("tier-" + tier.Id + "-help", tier.Help, tier.Milestone));

        var goals = MergeGoals(tier, idx, tiers, input.Config, enterMet, buildGoals);
        return new TierResult(tier.Id, returnTo, input.CurrentTierId, reason, enter, milestone, goals, tier.Limits, needs, requests, loss);
    }

    // ------------------------------------------------------------------ conditions

    private static ConditionResult EvalCondition(TierCondition c, WorldSnapshot w, AutomationConfig cfg, ConditionContext ctx)
    {
        var r = ConditionEvaluator.Evaluate(c, w, ctx);
        if (c.Check == "assembly" && c.Args.TryGetValue("complete", out var comp) && comp == "true" && r.Truth == Truth.Unknown)
        {
            string role = c.Args.TryGetValue("role", out var ro) ? ro : "ship";
            var view = ConditionEvaluator.View(w, role);
            if (view == null) return new ConditionResult(c, Truth.False, $"assembly '{role}' is not known");
            bool met = BlueprintMet(cfg, role, view);
            return new ConditionResult(c, met ? Truth.True : Truth.False, met ? $"assembly '{role}' meets its blueprint" : $"assembly '{role}' does not meet its blueprint yet");
        }
        return r;
    }

    private static bool BlueprintMet(AutomationConfig cfg, string role, AssemblyView v)
    {
        foreach (var t in cfg.Tiers)
            foreach (var bp in t.Blueprints.Where(b => ConditionEvaluator.SameName(b.Role, role)))
            {
                foreach (var m in bp.Modules)
                    if (v.Modules.Count(x => ConditionEvaluator.Matches(x.Name, x.TypeId, m.Item.Name, m.Item.TypeId)) < m.Count) return false;
                foreach (var s in bp.Sections)
                    if (v.Sections.Count(x => ConditionEvaluator.Matches(x.TypeName, x.TypeId, s.Item.Name, s.Item.TypeId)) < s.Count) return false;
            }
        return true;
    }

    // ------------------------------------------------------------------ goals

    private static List<GoalConfig> MergeGoals(TierConfig tier, int idx, IReadOnlyList<TierConfig> tiers, AutomationConfig cfg, bool enterMet, List<GoalConfig> build)
    {
        var merged = new List<(GoalConfig Goal, bool Upkeep)>();
        void Add(GoalConfig g, bool upkeep)
        {
            int i = merged.FindIndex(m => ConditionEvaluator.SameName(m.Goal.Item, g.Item));
            if (i < 0) { merged.Add((g, upkeep)); return; }
            var o = merged[i];
            var keepId = o.Upkeep ? o.Goal.Id : upkeep ? g.Id : o.Goal.Id;
            var og = o.Goal;
            merged[i] = (new GoalConfig(keepId, og.Item, og.Measure == StockMeasure.TankAndCargo || g.Measure == StockMeasure.TankAndCargo ? StockMeasure.TankAndCargo : og.Measure,
                Math.Max(og.Minimum, g.Minimum), Math.Max(og.Target, g.Target), Math.Min(og.Priority, g.Priority)), o.Upkeep || upkeep);
        }
        foreach (var u in cfg.Upkeep)
        {
            if (u.FromTier != null)
            {
                int from = -1;
                for (int i = 0; i < tiers.Count; i++) if (tiers[i].Id == u.FromTier) from = i;
                if (from < 0 || from > idx) continue;
            }
            Add(u.Goal, true);
        }
        if (enterMet) foreach (var g in tier.Stock) Add(g, false);
        var res = merged.Select(m => m.Goal).ToList();
        res.AddRange(build);
        return res;
    }

    // ------------------------------------------------------------------ blueprint needs

    internal static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (char ch in name.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        string s = sb.ToString().Trim('-');
        if (s.Length > 26) s = s[..26].TrimEnd('-');
        return s.Length == 0 ? "item" : s;
    }

    private static string K(double v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ errands

    internal static string ErrandId(TierConfig tier, ErrandWish e) => $"errand-{tier.Id}-{e.Name}";

    /// <summary>Open: not all of <c>done_when</c> holds and the host has not reported it done (by need id or by bare name).</summary>
    internal static bool ErrandOpen(TierConfig tier, ErrandWish e, TierInput input, ConditionContext ctx)
    {
        if (input.ErrandsDone.Contains(ErrandId(tier, e))) return false;
        if (e.Optional && input.ErrandFailures.GetValueOrDefault(ErrandId(tier, e)) >= 3) return false;   // optional: given up after 3 failures
        return !e.DoneWhen.All(c => ConditionEvaluator.Evaluate(c, input.World, ctx).Truth == Truth.True);
    }

    private static string ErrandText(ErrandWish e) => e.Name switch
    {
        "dock_supply" => "Dock at the Supply Dock and take what it hands out",
        "loot_container" => "Loot the container of the freighter wreck",
        "cut_debris" => e.Args.TryGetValue("pieces", out var p) ? $"Cut {p} pieces of debris for Control Frames" : "Cut debris for Control Frames",
        "slingshot" => "Fly to the Slingshot and cast through it",
        "scout" => "Scout the signal clusters, looking from 30 km first, to find ores and a quiet site",
        "return_to_base" => "Return to the base and check that it is still there",
        _ => "Do the errand " + e.Name,
    };

    private static bool MadeByVisibleRecipe(WorldSnapshot w, ItemRef item)
    {
        var ids = new HashSet<int>();
        if (item.TypeId.HasValue) ids.Add(item.TypeId.Value);
        else foreach (var kv in w.TypeNames) if (ConditionEvaluator.SameName(kv.Value, item.Name)) ids.Add(kv.Key);
        return ids.Count > 0 && w.Recipes.Any(r => r.Outputs.Any(o => ids.Contains(o.TypeId)));
    }

    // ------------------------------------------------------------------ blueprint needs

    private static void BuildNeeds(TierConfig tier, TierInput input, ConditionContext ctx, List<BuildNeed> needs, List<GoalConfig> goals, List<UserRequest> requests)
    {
        var w = input.World;
        int place = 0;
        var openErrands = tier.Errands.Where(e => ErrandOpen(tier, e, input, ctx)).ToList();
        bool tierHasSupplyErrand = tier.Errands.Any(e => e.Name is "dock_supply" or "loot_container");
        bool supplyErrandOpen = openErrands.Any(e => e.Name is "dock_supply" or "loot_container");
        var errandItems = new Dictionary<string, List<string>>(StringComparer.Ordinal);   // errand name -> items it may bring

        var generator = new List<BuildNeed>();
        var now = new List<BuildNeed>();         // install, link, online, charge, sections: what the app can do with what is aboard
        var obtain = new List<BuildNeed>();      // new items to get: after the errands
        var later = new List<BuildNeed>();       // other assemblies
        ItemRef? makeAtBase = null;              // a module whose parts are aboard, to be made by a machine in the base
        ItemRef? buildAtBase = null;             // a section whose parts are aboard, to be attached to the base

        foreach (var bp in tier.Blueprints)
        {
            bool aboard = ConditionEvaluator.SameName(bp.Role, w.AssemblyRole);
            if (!aboard)
            {
                bool known = w.OtherAssemblies.Any(a => ConditionEvaluator.SameName(a.Role, bp.Role));
                foreach (var m in bp.Modules)
                    later.Add(new BuildNeed($"{bp.Role}-{Slug(m.Item.Name)}", bp.Role, known ? NeedKind.ObtainItem : NeedKind.FoundAssembly, m.Item.Name, m.Item.TypeId, m.Count, null, LaterMilestone,
                        $"The {bp.Role} wants {m.Count} x {m.Item.Name}; {LaterMilestone}."));
                foreach (var s in bp.Sections)
                    later.Add(new BuildNeed($"{bp.Role}-{Slug(s.Item.Name)}", bp.Role, known ? NeedKind.AddSection : NeedKind.FoundAssembly, s.Item.Name, s.Item.TypeId, s.Count, null, LaterMilestone,
                        $"The {bp.Role} wants {s.Count} x section {s.Item.Name}; {LaterMilestone}."));
                continue;
            }

            bool earlierOpen = false;      // a section is small: its modules are made and fitted one after the other, in file order
            foreach (var wish in bp.Modules)
            {
                int order = place++;
                var item = wish.Item;
                string slug = Slug(item.Name) + (wish.In is null ? "" : "-in-" + Slug(wish.In.Name));
                var inside = wish.In is null ? null : w.Sections.Where(s => ConditionEvaluator.Matches(s.TypeName, s.TypeId, wish.In.Name, wish.In.TypeId)).ToList();
                if (wish.In is not null && KnownBase(w) is { } home && home.Sections.Any(s => s.TypeId == wish.In.TypeId) && !w.Sections.Any(s => home.Sections.Any(x => x.SectionId == s.SectionId)))
                {
                    // it belongs in the base: made here, carried there by the visit. While the base hangs on the ship it is fitted like any other module
                    if (BaseWishes(tier, home).Contains(wish))
                    {
                        double miss = wish.Count - home.Modules.Count(x => x.TypeId == item.TypeId) - w.Cargo.Where(x => x.TypeId == item.TypeId).Sum(x => x.Quantity);
                        if (miss > 0 && wish.Parts.Count > 0)
                        {
                            bool ready = true;
                            foreach (var (type, per) in wish.Parts)
                            {
                                goals.Add(new GoalConfig($"parts-{slug}-{type}", type.ToString(CultureInfo.InvariantCulture), StockMeasure.Cargo, per, per, 48));
                                ready &= w.Cargo.Where(x => x.TypeId == type).Sum(x => x.Quantity) >= per - 1e-6;
                            }
                            if (ready) makeAtBase ??= item;
                        }
                        else if (miss > 0) goals.Add(new GoalConfig("build-" + slug, item.TypeId!.Value.ToString(CultureInfo.InvariantCulture), StockMeasure.Cargo, wish.Count, wish.Count, Math.Min(99, 50 + order)));
                    }
                    continue;
                }
                if (inside is { Count: 0 } || inside is not null && earlierOpen) continue;      // the section comes first
                var nowList = new List<BuildNeed>();
                var obtainList = new List<BuildNeed>();
                bool known = ConditionEvaluator.NameKnown(w, item);
                var fittedMods = w.Modules.Where(m => ConditionEvaluator.Matches(m.Name, m.TypeId, item.Name, item.TypeId)
                    && (inside is null || inside.Any(s => s.SectionId == m.Placement?.SectionId))).ToList();
                int f = fittedMods.Count;
                if (inside is not null && f < wish.Count) earlierOpen = true;
                double c = w.Cargo.Where(x => ConditionEvaluator.Matches(x.Name, x.TypeId, item.Name, item.TypeId)).Sum(x => x.Quantity);
                int n = wish.Count;

                if (!known && !(tierHasSupplyErrand && f + c < n))
                {
                    string text = $"no fitted facility shows {item.Name}; check the spelling or fit the facility that makes it";
                    obtain.Add(new BuildNeed($"ship-{slug}", bp.Role, NeedKind.ObtainItem, item.Name, item.TypeId, wish.Count, null, text, $"Tier {tier.Id} wants {wish.Count} x {item.Name}: {text}."));
                    requests.Add(new UserRequest($"unknown-{slug}", $"Item '{item.Name}': {text}.", []));
                    continue;
                }
                bool isGenerator = fittedMods.Any(m => ConditionEvaluator.SameName(m.Group, "Power Generator")) || item.Name.Contains("Generator", StringComparison.OrdinalIgnoreCase);
                if (f + c < n)
                {
                    int missing = (int)Math.Ceiling(n - f - c);
                    if (tierHasSupplyErrand && (!known || !MadeByVisibleRecipe(w, item)))
                    {
                        // no recipe makes it: the dock or a wreck may hand it out (errand), and if that did not happen it is information only
                        if (supplyErrandOpen)
                        {
                            foreach (var e in openErrands.Where(e => e.Name is "dock_supply" or "loot_container"))
                            {
                                if (!errandItems.TryGetValue(e.Name, out var l)) errandItems[e.Name] = l = new List<string>();
                                l.Add($"{missing} x {item.Name}");
                            }
                        }
                        else
                        {
                            string info = $"not available yet: no visible recipe makes {item.Name} and the errand did not bring it";
                            obtainList.Add(new BuildNeed($"ship-{slug}-obtain", bp.Role, NeedKind.ObtainItem, item.Name, item.TypeId, missing, null, info,
                                $"Tier {tier.Id} wants {n} x {item.Name}: {f} fitted, {K(c)} in cargo; {info}."));
                        }
                    }
                    else
                    {
                        obtainList.Add(new BuildNeed($"ship-{slug}-obtain", bp.Role, NeedKind.ObtainItem, item.Name, item.TypeId, missing, null, null,
                            $"Tier {tier.Id} wants {n} x {item.Name}: {f} fitted, {K(c)} in cargo, {missing} more to obtain."));
                        string gid = "build-" + slug;
                        goals.Add(new GoalConfig(gid, item.TypeId.HasValue ? item.TypeId.Value.ToString(CultureInfo.InvariantCulture) : item.Name,
                            StockMeasure.Cargo, n - f, n - f, Math.Min(99, 50 + order)));
                    }
                }
                if (f < n && c > 0)
                {
                    int count = (int)Math.Min(c, n - f);
                    nowList.Add(new BuildNeed($"ship-{slug}-install", bp.Role, NeedKind.InstallModule, item.Name, item.TypeId, count, null, null,
                        inside is null ? $"Install {count} x {item.Name} from the cargo into the ship." : $"Install {count} x {item.Name} from the cargo into the {wish.In!.Name}.") { InSectionType = inside?[0].TypeId });
                }
                if (wish.Online)
                {
                    int onlineNow = fittedMods.Count(m => m.Online);
                    int stillWanted = Math.Max(0, Math.Min(n, f) - onlineNow);
                    foreach (var m in fittedMods.Where(m => !m.Online).OrderBy(m => m.ModuleId).Take(stillWanted))
                    {
                        bool link = m.OfflineReason != null && m.OfflineReason.Contains("link", StringComparison.OrdinalIgnoreCase);
                        string why = m.OfflineReason == null ? string.Empty : $" Reason: {m.OfflineReason}.";
                        string? blocker = !w.ShipPowered ? PowerOff : null;
                        nowList.Add(new BuildNeed($"ship-{slug}-{(link ? "link" : "online")}-{m.ModuleId.ToString(CultureInfo.InvariantCulture)}", bp.Role,
                            link ? NeedKind.LinkModule : NeedKind.BringOnline, item.Name, item.TypeId, 1, m.ModuleId, blocker,
                            (link ? $"Link {item.Name} (module {m.ModuleId.ToString(CultureInfo.InvariantCulture)})." : $"Switch {item.Name} (module {m.ModuleId.ToString(CultureInfo.InvariantCulture)}) online.") + why));
                    }
                }
                if (!string.IsNullOrEmpty(wish.Charge))
                    foreach (var m in fittedMods.Where(m => m.Charge == null).OrderBy(m => m.ModuleId))
                    {
                        bool any = ConditionEvaluator.SameName(wish.Charge, "any");
                        nowList.Add(new BuildNeed($"ship-{slug}-charge-{m.ModuleId.ToString(CultureInfo.InvariantCulture)}", bp.Role, NeedKind.LoadCharge, any ? "any charge" : wish.Charge, null, 1, m.ModuleId, null,
                            any ? $"Load whatever charge is on offer into {item.Name}." : $"Load {wish.Charge} into {item.Name}."));
                    }
                if (isGenerator) { generator.AddRange(nowList); generator.AddRange(obtainList); }
                else { now.AddRange(nowList); obtain.AddRange(obtainList); }
            }
            foreach (var s in bp.Sections)
            {
                place++;
                int have = w.Sections.Count(x => ConditionEvaluator.Matches(x.TypeName, x.TypeId, s.Item.Name, s.Item.TypeId));
                // a section that became the base is not built again
                have += w.OtherAssemblies.Sum(a => a.Sections.Count(x => w.Sections.All(o => o.SectionId != x.SectionId) && ConditionEvaluator.Matches(x.TypeName, x.TypeId, s.Item.Name, s.Item.TypeId)));
                // what the section is made of becomes goals; the section itself waits for them
                string? short_ = null;
                var recipe = s.Item.TypeId is int st ? w.Recipes.FirstOrDefault(r => r.Outputs.Any(o => o.TypeId == st)) : null;
                // the Assembler stands in the base: away from it the ship does not see the recipe (live 2026-12-20: it flew off without the parts)
                if (have < s.Count && recipe is null && s.ForBase && s.Parts.Count == 0) short_ = "its recipe is not known away from the base";
                var parts = recipe?.Inputs.Where(x => x.TypeId is not null).Select(x => (TypeId: x.TypeId!.Value, x.PerRun)).ToList() ?? s.Parts.Select(p => (TypeId: p.Key, PerRun: p.Value)).ToList();
                if (have < s.Count && !w.Facilities.Any(f => recipe is not null && f.Job?.RecipeId == recipe.RecipeId))      // one in the making or waiting for delivery needs no parts
                    foreach (var inp in parts)
                    {
                        double held = w.Cargo.Where(c => c.TypeId == inp.TypeId).Sum(c => c.Quantity);
                        string part = inp.TypeId.ToString(CultureInfo.InvariantCulture);
                        // in batches: the planner finds no route for a thousand bulky parts at once (Girders, 2026-12-19)
                        double step = inp.PerRun <= PartBatch || held >= inp.PerRun ? inp.PerRun : Math.Min(inp.PerRun, (Math.Floor(held / PartBatch) + 1) * PartBatch);
                        goals.Add(new GoalConfig($"section-{Slug(s.Item.Name)}-{part}", part, StockMeasure.Cargo, step, step, 48));
                        if (held < inp.PerRun - 1e-6) short_ = "its parts are being made";
                    }
                if (have < s.Count && s.ForBase && short_ is null && KnownBase(w) is { Aboard: false }) buildAtBase ??= s.Item;
                else if (have < s.Count)
                    now.Add(new BuildNeed($"ship-section-{Slug(s.Item.Name)}", bp.Role, NeedKind.AddSection, s.Item.Name, s.Item.TypeId, s.Count - have, null, short_ ?? (s.ForBase ? "the base is part of the ship now" : null),
                        $"Add {s.Count - have} x section {s.Item.Name} ({have} of {s.Count} present)."));
            }
        }

        // the base: its section is fitted out on the ship, then it is taken to its place and detached
        if (tier.Blueprints.Any(b => b.Role == "base") && !w.OtherAssemblies.Any(a => a.Role == "base")
            && tier.Blueprints.Where(b => b.Role == "ship").SelectMany(b => b.Modules).Select(m => m.In).FirstOrDefault(i => i is not null) is { TypeId: int baseType } shell
            && w.Sections.Any(s => s.TypeId == baseType))
        {
            bool open = generator.Concat(now).Concat(obtain).Any(n => n.Kind is NeedKind.InstallModule or NeedKind.ObtainItem or NeedKind.AddSection);
            now.Add(new BuildNeed(FoundBaseId, "base", NeedKind.FoundAssembly, shell.Name, baseType, 1, null, open ? BaseNotFittedOut : null,
                "Take the base section to a hidden place and detach it there."));
        }

        var wanted = new Dictionary<int, double>();
        foreach (var g in goals) if (int.TryParse(g.Item, NumberStyles.None, CultureInfo.InvariantCulture, out int gt)) wanted[gt] = Math.Max(wanted.GetValueOrDefault(gt), g.Target);
        if (buildAtBase is not null) now.Add(new BuildNeed(VisitBaseId, "base", NeedKind.FoundAssembly, "Base", null, 1, null, null, $"Build the {buildAtBase.Name} onto the base.") { Wanted = wanted, BuildSection = buildAtBase.TypeId });
        else if (makeAtBase is not null) now.Add(new BuildNeed(VisitBaseId, "base", NeedKind.FoundAssembly, "Base", makeAtBase.TypeId, 1, null, null, $"Make the {makeAtBase.Name} in the base and fit it there.") { Wanted = wanted, MakeThere = makeAtBase.TypeId });
        else if (VisitReason(tier, w, wanted) is { } visit) now.Add(new BuildNeed(VisitBaseId, "base", NeedKind.FoundAssembly, "Base", visit.Module, 1, null, null, visit.Why) { Wanted = wanted });

        // errands, in file order; only the first is unblocked
        var errandNeeds = new List<BuildNeed>();
        string? previous = null;
        foreach (var e in openErrands)
        {
            string id = ErrandId(tier, e);
            string text = ErrandText(e);
            if (errandItems.TryGetValue(e.Name, out var items)) text += $"; it may bring {string.Join(", ", items)}";
            string optional = e.Optional ? " (optional)" : string.Empty;
            bool failed = input.ErrandFailures.GetValueOrDefault(id) >= 3;   // required errand that failed 3 times: the user is asked with the tier help
            string? blocker = failed ? "failed 3 times and needs you" : previous == null ? null : $"waits for errand {previous}";
            if (failed) requests.Add(new UserRequest("errand-failed-" + id, tier.Help.Length > 0 ? tier.Help : $"The errand {e.Name} failed 3 times; please do it by hand.", e.DoneWhen));
            errandNeeds.Add(new BuildNeed(id, "ship", NeedKind.Errand, e.Name, null, 1, null, blocker, $"{text}{optional}.") { Errand = e });
            previous = id;
        }

        needs.AddRange(generator);
        needs.AddRange(now);
        needs.AddRange(errandNeeds);
        needs.AddRange(obtain);
        needs.AddRange(later);
    }
}
