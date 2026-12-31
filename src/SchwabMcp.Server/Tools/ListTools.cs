using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SchwabMcp.Server.Analysis;
using SchwabMcp.Server.Api;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.Server.Tools;

/// <summary>Watchlists and scans, kept on this server. Schwab's API has no access to the ones in thinkorswim.</summary>
[McpServerToolType]
public sealed class ListTools(UserData data, MarketData market, Screener screener)
{
    [McpServerTool(Name = "list_watchlists", ReadOnly = true)]
    [Description("The user's watchlists on this server. They are separate from the ones in thinkorswim.")]
    public Task<string> ListWatchlists() => ToolSupport.Run(() => Task.FromResult<object?>(new
    {
        watchlists = data.Watchlists().Select(w => new { name = w.Name, count = w.Symbols.Length, symbols = w.Symbols, updated = w.Updated }),
    }));

    [McpServerTool(Name = "get_watchlist", ReadOnly = true)]
    [Description("One watchlist with current quotes.")]
    public Task<string> GetWatchlist(string name, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var list = Find(name);
        var quotes = list.Symbols.Length == 0 ? new QuoteSet(new Dictionary<string, Quote>(), []) : await market.GetQuotesAsync(list.Symbols, ct);
        return new
        {
            name = list.Name,
            symbols = list.Symbols.Select(s => quotes.Found.GetValueOrDefault(s) is { } q
                ? new { symbol = s, last = q.Price, change = q.Change, percent_change = q.PercentChange, volume = q.Volume, description = q.Description }
                : new { symbol = s, last = (decimal?)null, change = (decimal?)null, percent_change = (decimal?)null, volume = (decimal?)null, description = (string?)"No quote found." }),
        };
    });

    private (string Name, string[] Symbols) Find(string name) => data.Watchlist(UserData.Name(name)) ?? throw new ArgumentException($"There is no watchlist called '{name}'.");

    [McpServerTool(Name = "save_watchlist", Destructive = true)]
    [Description("Creates a watchlist, or changes one.")]
    public Task<string> SaveWatchlist(string name, [Description("Up to 200 symbols in total.")] string[] symbols,
        [Description("replace (the whole list), add or remove.")] string mode = "replace") => ToolSupport.Run(() =>
    {
        var n = UserData.Name(name);
        var given = ToolSupport.Symbols(symbols, 200);
        var how = ToolSupport.Choice(mode, "mode", "REPLACE", "ADD", "REMOVE");
        var current = how switch { "REMOVE" => Find(n).Symbols, "ADD" => data.Watchlist(n)?.Symbols ?? [], _ => [] };
        string[] result = how == "REMOVE" ? [.. current.Except(given)] : [.. current.Union(given)];
        if (result.Length > 200) throw new ArgumentException("A watchlist can have at most 200 symbols.");
        data.SaveWatchlist(n, result);
        return Task.FromResult<object?>(new { saved = n, count = result.Length, symbols = result });
    });

    [McpServerTool(Name = "delete_watchlist", Destructive = true)]
    [Description("Deletes a watchlist from this server.")]
    public Task<string> DeleteWatchlist(string name) => ToolSupport.Run(() =>
        Task.FromResult<object?>(data.DeleteWatchlist(UserData.Name(name)) ? new { deleted = name.Trim() } : throw new ArgumentException($"There is no watchlist called '{name}'.")));

    [McpServerTool(Name = "run_scan", ReadOnly = true)]
    [Description("Finds the symbols that meet every condition, among given symbols, a watchlist or today's most active ones. It can't scan the whole market.")]
    public Task<string> RunScan([Description("The scan. Leave it out to run a saved one.")] ScanDefinition? scan = null, [Description("Name of a saved scan.")] string? name = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (scan is null == name is null) throw new ArgumentException("Give either 'scan' or the 'name' of a saved one.");
        var definition = scan ?? data.Scan<ScanDefinition>(UserData.Name(name)) ?? throw new ArgumentException($"There is no scan called '{name}'.");
        var r = await screener.RunAsync(definition, ct);
        return new
        {
            scanned = r.Scanned,
            matched = r.Matches.Count,
            matches = r.Matches.Take(definition.limit).Select(m => new { symbol = m.Symbol, description = m.Quote.Description, price = m.Quote.Price, percent_change = m.Quote.PercentChange, volume = m.Quote.Volume, values = m.Values }),
            skipped_missing_data = r.Skipped.Count > 0 ? r.Skipped : null,
            not_checked = r.Unchecked.Count > 0 ? r.Unchecked : null,
            note = r.Unchecked.Count > 0 ? "Too many symbols needed price history. Add a quote condition such as 'volume > 1000000' to narrow the scan first." : null,
        };
    });

    [McpServerTool(Name = "list_scans", ReadOnly = true)]
    [Description("The user's saved scans.")]
    public Task<string> ListScans() => ToolSupport.Run(() => Task.FromResult<object?>(new { scans = data.Scans().Select(s => new { name = s.Name, scan = JsonNode.Parse(s.Definition) }) }));

    [McpServerTool(Name = "save_scan", Destructive = true)]
    [Description("Saves a scan under a name, replacing any scan with the same name.")]
    public Task<string> SaveScan(string name, ScanDefinition scan) => ToolSupport.Run(() =>
    {
        var n = UserData.Name(name);
        Screener.Check(scan);
        data.SaveScan(n, scan);
        return Task.FromResult<object?>(new { saved = n });
    });

    [McpServerTool(Name = "delete_scan", Destructive = true)]
    [Description("Deletes a saved scan.")]
    public Task<string> DeleteScan(string name) => ToolSupport.Run(() =>
        Task.FromResult<object?>(data.DeleteScan(UserData.Name(name)) ? new { deleted = name.Trim() } : throw new ArgumentException($"There is no scan called '{name}'.")));
}
