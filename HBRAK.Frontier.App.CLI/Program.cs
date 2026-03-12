using HBRAK.Frontier.Authorization.Api.Data;
using HBRAK.Frontier.Authorization.Api.Service;
using HBRAK.Frontier.Authorization.Service;
using HBRAK.Frontier.CLI;
using HBRAK.Frontier.Communication.Api.Data.Chain.Enums;
using HBRAK.Frontier.Communication.Api.Data.Chain.SmartAssemblies;
using HBRAK.Frontier.Communication.Api.Data.Info;
using HBRAK.Frontier.Communication.Api.Service;
using HBRAK.Frontier.Communication.Chain.Service;
using HBRAK.Frontier.Communication.Chain.Sui.Extensions;
using HBRAK.Frontier.Communication.Chain.Sui.Options;
using HBRAK.Frontier.Database.Indexer.Raw;
using HBRAK.Frontier.Database.Indexer.Raw.Context;
using HBRAK.Frontier.Database.Indexer.Raw.Sui.Indexer;
using HBRAK.Frontier.Database.Indexer.Raw.Sui.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HBRAK.Frontier.Cli;

internal static class Program
{
    private static readonly Random Rng = new();
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Configuration
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);

        builder.Services.Configure<ApiServiceOptions>(
            builder.Configuration.GetSection("Api"));
        builder.Services.Configure<AuthorizationServiceOptions>(
            builder.Configuration.GetSection("Authorization"));

        // Sui chain services (IChainService + IChainContracts)
        builder.Services.AddSuiChainServices(builder.Configuration);

        // Sui indexer options
        builder.Services.Configure<SuiRawIndexerOptions>(
            builder.Configuration.GetSection("Indexer"));

        builder.Logging.ClearProviders();
        builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
        builder.Logging.AddConsole();
        builder.Logging.AddDebug();

        var indexerOpts = builder.Configuration.GetSection("Indexer").Get<SuiRawIndexerOptions>() ?? new();

        builder.Services.AddDbContextPool<FrontierRawDb>(o =>
                o.UseSqlite($"Data Source={Environment.ExpandEnvironmentVariables(indexerOpts.SqlitePath)}"));

        builder.Services.AddSingleton<IAuthorizationService, AuthorizationService>();
        builder.Services.AddSingleton<ITokenStore, WindowsDpapiTokenStore>();
        builder.Services.AddSingleton<IApiService, ApiService>();

        builder.Services.AddSingleton<IRawIndexer, SuiRawIndexer>();
        builder.Services.AddHostedService<RawIngestHostedService>();

        var host = builder.Build();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FrontierRawDb>();

            // Ensure directory exists (SQLite won't create nested folders)
            var cs = db.Database.GetDbConnection().ConnectionString;
            var dataSource = new SqliteConnectionStringBuilder(cs).DataSource;
            var dir = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);

            // Create database file + tables from current model (no migrations)
            var creator = db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>();

            if (!await creator.ExistsAsync())
                await creator.CreateAsync();

            if (!await creator.HasTablesAsync())
                await creator.CreateTablesAsync();

            await LogTablesAsync(db);
        }

        await host.RunAsync();

        var auth = host.Services.GetRequiredService<IAuthorizationService>();
        var chain = host.Services.GetRequiredService<IChainService>();
        var contracts = host.Services.GetRequiredService<IChainContracts>();
        var api = host.Services.GetRequiredService<IApiService>();

        return;

        var bridge = new VaultSignIn();
        var signed = await bridge.RunAsync(expectedNetwork: "mainnet", ct: new());
        var address = signed?.Address ?? null;

        if (string.IsNullOrWhiteSpace(address))
        {
            Console.WriteLine("No address obtained from signing, exiting.");
            return;
        }

        var character = await api.GetSmartCharacterAdressAsync(address);
        Console.WriteLine($"Logged into vault as: {character!.Name} - {character.Address}");

        await TestAuth(auth);

        return;

        var tribes = await api.GetTribesAsync();
        var TribeRef = tribes.FirstOrDefault(c => c.Name == "Wandering Order of the Last Frontier");
        var targetTribe = await api.GetTribeIdAsync(TribeRef.Id.ToString());

        foreach (var member in targetTribe.Members)
        {
            await GetAssets(api, member.Address);
        }

        return;
    }

    static async Task LogTablesAsync(DbContext db)
    {
        Console.WriteLine("EF model tables:");
        foreach (var et in db.Model.GetEntityTypes())
            Console.WriteLine($" - {et.GetSchema() ?? "main"}.{et.GetTableName()}");

        Console.WriteLine("SQLite actual tables:");
        var rows = await db.Database
            .SqlQueryRaw<string>("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;")
            .ToListAsync();
        foreach (var t in rows) Console.WriteLine($" * {t}");
    }

    public static async Task GetAssets(IApiService api, string characterId)
    {
        var characterData = await api.GetSmartCharacterAdressAsync(characterId);
        if (characterData is null)
        {
            Console.WriteLine($"Character with id {characterId} not found");
            return;
        }

        var smartAssemblies = characterData?.SmartAssemblies.OrderBy(assembly => assembly.SolarSystem.Id).ToList();

        Console.WriteLine($"------ {characterData!.Name} ------------------------------");
        Console.WriteLine($"{characterData.Name} has {smartAssemblies?.Count ?? 0} smart assemblies");

        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.SmartStorageUnit.ToString()).Count()} SmartStorageUnit");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.SmartGate.ToString()).Count()} SmartGate");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.SmartTurret.ToString()).Count()} SmartTurret");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.Manufacturing.ToString()).Count()} Manufacturing");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.Refinery.ToString()).Count()} Refinery");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.NetworkNode.ToString()).Count()} NetworkNode");
        Console.WriteLine($"-- {smartAssemblies?.Where(a => a.Type == SmartAssemblyType.SmartHangar.ToString()).Count()} SmartHangar");

        if (characterData.Name == "Paarth")
        {
            Console.WriteLine($"**** skipping details because Paarth just takes too long");
            return;
        }

        foreach (var smartRef in smartAssemblies ?? [])
        {
            var smartThing = await api.GetSmartAssemblyIdAsync(smartRef.Id);

            var TypeId = smartThing?.TypeId ?? 0;
            var type = await api.GetTypeIdAsync(TypeId.ToString());

            Console.WriteLine($"{smartThing!.SolarSystem.Name}: State({smartThing.State}), {type!.Name}, {type.CategoryName} '{smartThing.Name}' {smartThing.Id}");

            switch (smartThing)
            {
                case SmartAssemblyGate thing:

                    if (string.IsNullOrWhiteSpace(thing.Gate.DestinationId)){
                        Console.WriteLine($"-- Not linked");
                        break;
                    }

                    var toGate = await api.GetSmartAssemblyIdAsync(thing.Gate.DestinationId) as SmartAssemblyGate;
                    Console.WriteLine($"-- Linked:({toGate!.Gate.Linked}), To: {toGate.SolarSystem}");
                    break;
                case SmartAssemblyNetworkNode thing:
                    Console.WriteLine($"-- Burning:({thing.NetworkNode.Burn.IsBurning}), EnergyReserve: {thing.NetworkNode.TotalReservedEnergy}");
                    break;
                case SmartAssemblyStorageUnit thing:
                    foreach (var item in thing.Storage.MainInventory.Items)
                    {
                        Console.WriteLine($"-- Item: {item.Name}, Amount: {item.Quantity}");
                    }
                    break;
                default:
                    break;
            }
        }
    }

    public static async Task TestChain(IApiService api, IChainService chain, IChainContracts contracts)
    {
        Console.WriteLine("=== Testing Chain ===");

        // Node info
        var nodeInfo = await chain.GetNodeInfoAsync();
        Console.WriteLine($"Node info: {nodeInfo}");

        var checkpoint = await chain.GetLatestCheckpointAsync();
        Console.WriteLine($"Latest checkpoint: {checkpoint}");

        Console.WriteLine("Getting smart characters");
        var chars = await api.GetSmartCharactersAsync();
        var hoelbrakRef = chars.FirstOrDefault(c => c.Name == "Hoelbrak");
        var hoelbrak = await api.GetSmartCharacterAdressAsync(hoelbrakRef?.Address ?? string.Empty);

        Console.WriteLine("Getting all smart gate references");
        var gatesRef = await api.GetSmartAssembliesAsync(SmartAssemblyType.SmartGate);

        Console.WriteLine("Getting full gate info per reference");
        List<SmartAssemblyGate> gates = [];
        foreach (var gateRef in gatesRef)
        {
            var gate = await api.GetSmartAssemblyIdAsync(gateRef.Id) as SmartAssemblyGate;
            if (gate is null) continue;
            gates.Add(gate);
        }

        if (hoelbrak is null)
        {
            Console.WriteLine("Could not find Hoelbrak character");
            return;
        }

        foreach (var gate in gates)
        {
            SmartAssemblyGate? toGate = gates.FirstOrDefault(g => g.Gate.DestinationId == gate.Id);

            if (toGate is null)
            {
                Console.WriteLine($"Error: *Gate {gate.Id}, in: '{gate.SolarSystem.Name}' has no destination set*");
                continue;
            }

            // Use gate object IDs directly (Sui object IDs are strings)
            bool isOnline = await contracts.MoveViewAsync<bool>(
                "SmartGateSystem", "areGatesOnline",
                args: [gate.Id, toGate.Id]) ?? false;

            if (!isOnline)
            {
                Console.WriteLine($"Gate {gate.Id}, From:'{gate.SolarSystem.Name}', To:'{toGate.SolarSystem.Name}' is OFFLINE");
                continue;
            }

            bool canJump = await contracts.MoveViewAsync<bool>(
                "SmartGateSystem", "canJump",
                args: [hoelbrak.Id, gate.Id, toGate.Id]) ?? false;

            Console.WriteLine($"Character: '{hoelbrak.Name}' {(canJump ? "CAN" : "CAN NOT")} jump from Gate '{gate.SolarSystem.Name}' to '{toGate.SolarSystem.Name}'");
        }
    }

    public static async Task FindSpecificTypeNameInStorages(string name, IApiService api)
    {
        Console.WriteLine("=== Api function chaining ===");

        List<SmartAssemblyStorageUnit> storages = [];

        Console.WriteLine($"Fetching specific types (Name = {name}) in storages");
        var types = await api.GetTypesAsync(100);
        var idSet = types
            .Where(t => t.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.Id)
            .ToHashSet();

        Console.WriteLine($"Found {idSet.Count} types with name: {name}");
        if (idSet.Count == 0) return;

        Console.WriteLine("Fetching all storage refs");
        var storageRefs = await api.GetSmartAssembliesAsync(SmartAssemblyType.SmartStorageUnit);

        var distinctRefs = storageRefs
            .DistinctBy(r => r.Id)
            .ToList();

        int current = 0;
        foreach (var storageRef in distinctRefs)
        {
            Console.Write($"\rFetching storage by reference {current}/{distinctRefs.Count}");
            var storage = await api.GetSmartAssemblyIdAsync(storageRef.Id) as SmartAssemblyStorageUnit;
            if (storage is not null)
                storages.Add(storage);
            current++;
        }
        Console.WriteLine();

        storages = storages
            .DistinctBy(s => s.Id)
            .ToList();

        var storagesWithType = storages
            .Select(s => new
            {
                Storage = s,
                PerType = (s?.Storage?.MainInventory?.Items ?? Enumerable.Empty<InventoryItem>())
                    .Where(i => idSet.Contains(i.TypeId))
                    .GroupBy(i => i.TypeId)
                    .Select(g => new
                    {
                        TypeId = g.Key,
                        Name = g.First().Name,
                        Qty = g.Sum(x => x.Quantity)
                    })
                    .ToList()
            })
            .Where(x => x.PerType.Count > 0)
            .OrderByDescending(x => x.PerType.Sum(t => t.Qty))
            .ToList();

        Console.WriteLine($"{storagesWithType.Count} storages found with {name}");

        foreach (var x in storagesWithType)
        {
            var owner = x.Storage.Owner?.Name ?? "<unknown>";
            var system = x.Storage.SolarSystem?.Name ?? "<unknown>";
            var storageName = x.Storage.Name ?? string.Empty;
            var storageId = x.Storage.Id;

            foreach (var t in x.PerType)
            {
                Console.WriteLine($"{owner} has {t.Qty} {t.Name} stored in {system} - {storageName} - {storageId}");
            }
        }
    }

    public static async Task TestAuth(IAuthorizationService auth)
    {
        try
        {
            await auth.LoadAndRefreshAllAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error during loading and refreshing tokens: " + ex.Message);
        }

        if (auth.Tokens.Count == 0)
        {
            Console.WriteLine("No tokens found, please add a token from website cookie.");
            Console.Write("Paste token: ");
            string? code = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(code))
            {
                Console.WriteLine("No token provided, exiting.");
                return;
            }
            await auth.AddTokenFromWebsiteCookie(code);
        }

        foreach (var token in auth.Tokens)
        {
            Console.WriteLine($"Token for {token.EveSub} (expires at {token.ExpiresAt})");
        }

        ApiToken? accessToken = auth.Tokens.FirstOrDefault();
        accessToken = await auth.RefreshAsync(accessToken!);
    }

    public static async Task TestApi(ApiToken? accessToken, IApiService api)
    {
        // Config/health endpoints
        await RunConfigTests(api);

        // --------- Chain endpoints ---------
        await RunListTest(
            "Killmails",
            () => api.GetKillMailsAsync(100),
            id => api.GetKillMailIdAsync(id),
            k => $"{k?.Id}: {k?.Killer?.Name} --killed-> {k?.Victim?.Name}");

        await RunListTestCharacters(
            "Smart Characters",
            () => api.GetSmartCharactersAsync(100),
            adress => api.GetSmartCharacterAdressAsync(adress),
            c => $"{c?.Name ?? "(no name)"} ({c?.Id}) sui={c?.SuiAddress}");

        // --------- Game endpoints ---------
        await RunListTestFuel(
            "Fuels",
            () => api.GetFuelsAsync(100),
            f => $"{f?.Type?.Name} efficiency={f?.Efficiency}");

        if (accessToken is not null)
        {
            await RunListTest(
                "Smart Character Jumps",
                () => api.GetSmartCharacterJumpsAsync(accessToken, 100),
                id => api.GetSmartCharacterJumpIdAsync(id, accessToken),
                j => $"{j?.Ship?.TypeId} from {j?.Origin?.Name} --jump-> {j?.Destination?.Name} at {j?.Time}");
        }
        else
        {
            Console.WriteLine("No access token available for Smart Character Jumps; skipping.");
        }

        await RunListTest(
            "Solar Systems",
            () => api.GetSolarSystemsAsync(100),
            id => api.GetSolarSystemIdAsync(id),
            s => $"{s?.Name} (region {s?.RegionId})");

        await RunListTest(
            "Tribes",
            () => api.GetTribesAsync(100),
            id => api.GetTribeIdAsync(id),
            t => $"{t?.Name} [{t?.NameShort}] members={t?.MemberCount}");

        await RunListTest(
            "Types",
            () => api.GetTypesAsync(100),
            id => api.GetTypeIdAsync(id),
            t => $"{t?.Name} (cat {t?.CategoryName})");

        await RunSmartAssembliesByTypeAsync(api, 100);
    }

    private static async Task RunConfigTests(IApiService api)
    {
        Console.WriteLine("=== Config/Health ===");

        var config = await api.GetConfigAsync();
        foreach (var c in config ?? [])
        {
            Console.WriteLine($"Config name={c.Name}, network={c.Network}, pkg={c.WorldPackageId}");
        }

        var health = await api.GetHealthAsync();
        Console.WriteLine($"Health ok={health?.Ok}");

        Console.WriteLine();
    }

    private static async Task RunListTest<TList, TSingle>(
        string label,
        Func<Task<List<TList>>> listFunc,
        Func<string, Task<TSingle?>> singleFunc,
        Func<TSingle?, string> displayFunc)
        where TList : class
        where TSingle : class
    {
        Console.WriteLine($"=== {label} ===");

        var list = await WithLoadingDots(() => listFunc());
        Console.WriteLine($"Got {list.Count} {label}");

        if (list.Count > 0)
        {
            var random = list[Rng.Next(list.Count)];
            var idProp = typeof(TList).GetProperty("Id");
            var id = idProp?.GetValue(random)?.ToString();

            if (!string.IsNullOrEmpty(id))
            {
                var single = await singleFunc(id);
                if (single is not null)
                {
                    Console.WriteLine($"Random single picked: {displayFunc(single)}");
                }
            }
            else
            {
                Console.WriteLine("Could not determine ID property.");
            }
        }

        Console.WriteLine();
    }

    private static async Task RunListTestCharacters<TList, TSingle>(
    string label,
    Func<Task<List<TList>>> listFunc,
    Func<string, Task<TSingle?>> singleFunc,
    Func<TSingle?, string> displayFunc)
    where TList : class
    where TSingle : class
    {
        Console.WriteLine($"=== {label} ===");

        var list = await WithLoadingDots(() => listFunc());
        Console.WriteLine($"Got {list.Count} {label}");

        if (list.Count > 0)
        {
            var random = list[Rng.Next(list.Count)];
            var adressProp = typeof(TList).GetProperty("Address");
            var adress = adressProp?.GetValue(random)?.ToString();

            if (!string.IsNullOrEmpty(adress))
            {
                var single = await singleFunc(adress);
                if (single is not null)
                {
                    Console.WriteLine($"Random single picked: {displayFunc(single)}");
                }
            }
            else
            {
                Console.WriteLine("Could not determine ID property.");
            }
        }

        Console.WriteLine();
    }

    private static async Task RunSmartAssembliesByTypeAsync(IApiService api, int limit = 100)
    {
        Console.WriteLine("=== Smart Assemblies ===");

        var list = await WithLoadingDots(() => api.GetSmartAssembliesAsync(null, limit));

        if (list is null || list.Count == 0)
        {
            Console.WriteLine("No smart assemblies returned.");
            Console.WriteLine();
            return;
        }

        var groups = list
            .GroupBy(sa => sa?.Type?.ToString() ?? "Unknown")
            .OrderBy(g => g.Key)
            .ToList();

        var picks = new List<SmartAssemblyReference>();
        foreach (var g in groups)
        {
            var arr = g.Where(x => x is not null).ToList();
            if (arr.Count == 0) continue;
            var pick = arr[Rng.Next(arr.Count)];
            picks.Add(pick);
        }

        foreach (var pick in picks)
        {
            var id = pick.Id?.ToString();
            if (string.IsNullOrWhiteSpace(id))
            {
                Console.WriteLine($"[Skip] Missing Id for type {pick.Type}");
                continue;
            }

            SmartAssemblyBase? full = null;
            try
            {
                full = await api.GetSmartAssemblyIdAsync(id);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Error] Fetching assembly {id} ({pick.Type}): {ex.Message}");
            }

            var typeText = full?.Type.ToString() ?? pick.Type?.ToString() ?? "Unknown";
            string name = full?.Name ?? pick.Name;
            if (string.IsNullOrEmpty(name)) name = "(unnamed)";
            string sys = full?.SolarSystem?.Name ?? pick.SolarSystem?.Name ?? string.Empty;
            Console.WriteLine($"• {typeText,-18} {name}  —  {sys}  (id {id})");
        }

        Console.WriteLine();
    }

    private static async Task RunListTestFuel<TSingle>(
    string label,
    Func<Task<List<TSingle>>> listFunc,
    Func<TSingle?, string> displayFunc)
    where TSingle : class
    {
        Console.WriteLine($"=== {label} ===");

        var list = await WithLoadingDots(() => listFunc());
        Console.WriteLine($"Got {list.Count} {label}");

        if (list.Count > 0)
        {
            TSingle random = list[Rng.Next(list.Count)];
            Console.WriteLine($"Random single picked: {displayFunc(random)}");
        }

        Console.WriteLine();
    }

    private static async Task<T> WithLoadingDots<T>(Func<Task<T>> action, string message = "Loading, this may take a while")
    {
        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var loader = Task.Run(async () =>
        {
            int dots = 0;
            while (!token.IsCancellationRequested)
            {
                dots = (dots % 10) + 1;
                var text = $"{message}{new string('.', dots)}";
                Console.Write($"\r{text}   ");
                await Task.Delay(500, token).ContinueWith(_ => { });
            }
        }, token);

        try
        {
            var result = await action();
            return result;
        }
        finally
        {
            cts.Cancel();
            Console.Write("\r" + new string(' ', Console.WindowWidth - 1) + "\r");
        }
    }
}
