using System.Text.Json;

namespace HBRAK.Frontier.Ghost.Safety;

public sealed record CatalogCommand(string Name, string Scope, string Effect, string? WalletWhen, double MaxDurationS, JsonElement InputSchema, string Description);
