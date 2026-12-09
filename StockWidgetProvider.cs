using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Windows.Widgets;
using Microsoft.Windows.Widgets.Providers;
using Win11StockWidget.Models;
using Win11StockWidget.Services;

namespace Win11StockWidget;

[ComVisible(true)]
[ComDefaultInterface(typeof(IWidgetProvider))]
[Guid("D4A8C1E2-7B3F-4E91-9A2D-6F8E1C5B3A40")]
public sealed class StockWidgetProvider : IWidgetProvider, IWidgetProvider2
{
    private const int RefreshIntervalSeconds = 5;
    private const int MaxSymbolsCount = 20;

    private static readonly object SyncLock = new();
    private static readonly Dictionary<string, CompactWidgetInfo> RunningWidgets = new();
    private static readonly ConcurrentDictionary<string, int> UpdatingFlags = new();
    private static readonly ConcurrentDictionary<string, StockQuote> QuoteCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ManualResetEvent EmptyWidgetListEvent = new(false);

    private readonly StockQuoteService _quoteService = new();
    private readonly string _mainTemplate;
    private readonly string _manageTemplate;
    private readonly Timer _refreshTimer;

    public StockWidgetProvider()
    {
        var baseDir = AppContext.BaseDirectory;
        _mainTemplate = File.ReadAllText(Path.Combine(baseDir, "Templates", "StockWidgetTemplate.json"));
        _manageTemplate = File.ReadAllText(Path.Combine(baseDir, "Templates", "StockManageTemplate.json"));

        RecoverRunningWidgets();

        // 每 5 秒自动刷新处于活跃状态的小组件（带防重入保护）
        _refreshTimer = new Timer(
            _ => RefreshAllActiveWidgets(),
            null,
            TimeSpan.FromSeconds(RefreshIntervalSeconds),
            TimeSpan.FromSeconds(RefreshIntervalSeconds));
    }

    public static ManualResetEvent GetEmptyWidgetListEvent() => EmptyWidgetListEvent;

    public void CreateWidget(WidgetContext widgetContext)
    {
        var info = GetOrCreateWidget(widgetContext, null);
        _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        lock (SyncLock)
        {
            RunningWidgets.Remove(widgetId);
            UpdatingFlags.TryRemove(widgetId, out _);
            if (RunningWidgets.Count == 0)
            {
                EmptyWidgetListEvent.Set();
            }
        }
    }

    public void Activate(WidgetContext widgetContext)
    {
        var info = GetOrCreateWidget(widgetContext, null);
        lock (SyncLock)
        {
            info.IsActive = true;
            info.Size = widgetContext.Size;
        }
        _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
    }

    public void Deactivate(string widgetId)
    {
        lock (SyncLock)
        {
            if (RunningWidgets.TryGetValue(widgetId, out var info))
            {
                info.IsActive = false;
            }
        }
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs contextChangedArgs)
    {
        var info = GetOrCreateWidget(contextChangedArgs.WidgetContext, null);
        lock (SyncLock)
        {
            info.Size = contextChangedArgs.WidgetContext.Size;
            info.PageIndex = 0;
        }
        _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: true);
    }

    public void OnCustomizationRequested(WidgetCustomizationRequestedArgs customizationInvokedArgs)
    {
        var info = GetOrCreateWidget(customizationInvokedArgs.WidgetContext, null);
        lock (SyncLock)
        {
            info.InCustomization = true;
            info.StatusMessage = null;
        }
        _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
    }

    public void OnActionInvoked(WidgetActionInvokedArgs actionInvokedArgs)
    {
        var info = GetOrCreateWidget(actionInvokedArgs.WidgetContext, null);
        var verb = actionInvokedArgs.Verb;

        switch (verb)
        {
            case "refresh":
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "prev_page":
                lock (SyncLock)
                {
                    int totalPages = GetTotalPages(info.Config.Symbols.Count, info.Size);
                    if (totalPages > 1)
                        info.PageIndex = (info.PageIndex - 1 + totalPages) % totalPages;
                }
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: true);
                break;

            case "next_page":
                lock (SyncLock)
                {
                    int totalPages = GetTotalPages(info.Config.Symbols.Count, info.Size);
                    if (totalPages > 1)
                        info.PageIndex = (info.PageIndex + 1) % totalPages;
                }
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: true);
                break;

            case "open_manage":
                lock (SyncLock)
                {
                    info.InCustomization = true;
                    info.StatusMessage = null;
                }
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "exit_manage":
                lock (SyncLock)
                {
                    info.InCustomization = false;
                    info.StatusMessage = null;
                }
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "toggle_color":
                lock (SyncLock)
                {
                    info.Config.RedUpGreenDown = !info.Config.RedUpGreenDown;
                    info.StatusMessage = info.Config.RedUpGreenDown ? "已切换为红涨绿跌" : "已切换为绿涨红跌";
                }
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "add_stock":
                HandleAddStock(info, actionInvokedArgs.Data);
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "remove_stock":
                HandleRemoveStock(info, actionInvokedArgs.Data);
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;

            case "move_up":
            case "move_top":
                HandleMoveStock(info, actionInvokedArgs.Data, toTop: verb == "move_top");
                _ = UpdateWidgetAsync(info.WidgetId, preferCacheFirst: false);
                break;
        }
    }

    private static int GetPageSize(WidgetSize size) => size switch
    {
        WidgetSize.Small => 2,
        WidgetSize.Medium => 4,
        WidgetSize.Large => 6,
        _ => 4
    };

    private static int GetTotalPages(int totalCount, WidgetSize size)
    {
        int pageSize = GetPageSize(size);
        return Math.Max(1, (int)Math.Ceiling(totalCount / (double)pageSize));
    }

    private static void HandleAddStock(CompactWidgetInfo info, string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("newSymbol", out var symProp)) return;
            var normalized = StockQuoteService.NormalizeSymbol(symProp.GetString() ?? string.Empty);
            if (string.IsNullOrEmpty(normalized)) return;

            lock (SyncLock)
            {
                if (info.Config.Symbols.Any(s => s.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    info.StatusMessage = $"{normalized} 已在自选列表中";
                }
                else if (info.Config.Symbols.Count >= MaxSymbolsCount)
                {
                    info.StatusMessage = $"最多支持添加 {MaxSymbolsCount} 只股票";
                }
                else
                {
                    info.Config.Symbols.Add(normalized);
                    info.StatusMessage = $"已添加 {normalized}";
                }
            }
        }
        catch
        {
            lock (SyncLock) { info.StatusMessage = "代码格式无效，请重试"; }
        }
    }

    private static void HandleRemoveStock(CompactWidgetInfo info, string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("symbol", out var symProp)) return;
            var target = symProp.GetString();
            if (string.IsNullOrWhiteSpace(target)) return;

            lock (SyncLock)
            {
                info.Config.Symbols.RemoveAll(s => s.Equals(target, StringComparison.OrdinalIgnoreCase));
                int totalPages = GetTotalPages(info.Config.Symbols.Count, info.Size);
                if (info.PageIndex >= totalPages) info.PageIndex = Math.Max(0, totalPages - 1);
                info.StatusMessage = $"已移除 {target}";
            }
        }
        catch
        {
            // Ignore malformed payload
        }
    }

    private static void HandleMoveStock(CompactWidgetInfo info, string rawJson, bool toTop)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("symbol", out var symProp)) return;
            var target = symProp.GetString();
            if (string.IsNullOrWhiteSpace(target)) return;

            lock (SyncLock)
            {
                var list = info.Config.Symbols;
                int idx = list.FindIndex(s => s.Equals(target, StringComparison.OrdinalIgnoreCase));
                if (idx <= 0) return;
                int newIdx = toTop ? 0 : idx - 1;
                var item = list[idx];
                list.RemoveAt(idx);
                list.Insert(newIdx, item);
                info.StatusMessage = toTop ? $"已将 {item} 置顶" : $"已上移 {item}";
            }
        }
        catch
        {
            // Ignore malformed payload
        }
    }

    private async Task UpdateWidgetAsync(string widgetId, bool preferCacheFirst)
    {
        if (!UpdatingFlags.TryAdd(widgetId, 1))
            return;

        try
        {
            CompactWidgetInfo? snapshot;
            lock (SyncLock)
            {
                if (!RunningWidgets.TryGetValue(widgetId, out var current)) return;
                int totalPages = GetTotalPages(current.Config.Symbols.Count, current.Size);
                if (current.PageIndex >= totalPages) current.PageIndex = 0;

                snapshot = new CompactWidgetInfo
                {
                    WidgetId = current.WidgetId,
                    WidgetName = current.WidgetName,
                    Size = current.Size,
                    IsActive = current.IsActive,
                    InCustomization = current.InCustomization,
                    PageIndex = current.PageIndex,
                    StatusMessage = current.StatusMessage,
                    Config = new WidgetConfig
                    {
                        Symbols = new List<string>(current.Config.Symbols),
                        RedUpGreenDown = current.Config.RedUpGreenDown
                    }
                };
            }

            string customStateJson = JsonSerializer.Serialize(snapshot.Config);

            if (snapshot.InCustomization)
            {
                var managePayload = new
                {
                    statusMessage = snapshot.StatusMessage ?? string.Empty,
                    colorModeLabel = snapshot.Config.RedUpGreenDown ? "红涨绿跌" : "绿涨红跌",
                    symbols = snapshot.Config.Symbols.Select(s => new { symbol = s }).ToList()
                };

                WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(widgetId)
                {
                    Template = _manageTemplate,
                    Data = JsonSerializer.Serialize(managePayload),
                    CustomState = customStateJson
                });
                return;
            }

            int pageSize = GetPageSize(snapshot.Size);
            int pages = GetTotalPages(snapshot.Config.Symbols.Count, snapshot.Size);
            var pageSymbols = snapshot.Config.Symbols
                .Skip(snapshot.PageIndex * pageSize)
                .Take(pageSize)
                .ToList();

            // 翻页/切换尺寸时若缓存命中，先秒切渲染提升响应速度
            if (preferCacheFirst && pageSymbols.Count > 0 && pageSymbols.All(s => QuoteCache.ContainsKey(s)))
            {
                var cachedQuotes = pageSymbols.Select(s => QuoteCache[s]).ToList();
                PushMainCard(widgetId, snapshot, cachedQuotes, pages, customStateJson);
            }

            var freshQuotes = await _quoteService.FetchQuotesAsync(pageSymbols);
            foreach (var q in freshQuotes.Where(x => x.IsValid))
            {
                QuoteCache[q.Symbol] = q;
            }

            PushMainCard(widgetId, snapshot, freshQuotes, pages, customStateJson);
        }
        finally
        {
            UpdatingFlags.TryRemove(widgetId, out _);
        }
    }

    private void PushMainCard(
        string widgetId,
        CompactWidgetInfo snapshot,
        List<StockQuote> quotes,
        int totalPages,
        string customStateJson)
    {
        var mainPayload = new
        {
            updatedAt = DateTime.Now.ToString("HH:mm:ss"),
            hasMultiplePages = totalPages > 1,
            pageLabel = $"第 {snapshot.PageIndex + 1} / {totalPages} 页（共 {snapshot.Config.Symbols.Count} 只）",
            stocks = quotes.Select(q => new
            {
                name = q.DisplayName,
                symbol = q.Symbol,
                price = q.IsValid ? q.FormattedPrice : "--",
                changePercent = q.IsValid ? q.FormattedChangePercent : "获取失败",
                changeColor = ResolveColor(q.ChangePercent, q.IsValid, snapshot.Config.RedUpGreenDown)
            }).ToList()
        };

        WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(widgetId)
        {
            Template = _mainTemplate,
            Data = JsonSerializer.Serialize(mainPayload),
            CustomState = customStateJson
        });
    }

    private static string ResolveColor(decimal changePercent, bool isValid, bool redUpGreenDown)
    {
        if (!isValid || changePercent == 0m) return "Default";
        bool isUp = changePercent > 0m;
        if (redUpGreenDown)
            return isUp ? "Attention" : "Good";
        return isUp ? "Good" : "Attention";
    }

    private void RecoverRunningWidgets()
    {
        try
        {
            var widgetInfos = WidgetManager.GetDefault().GetWidgetInfos();
            if (widgetInfos is null) return;
            foreach (var info in widgetInfos)
            {
                GetOrCreateWidget(info.WidgetContext, info.CustomState);
            }
        }
        catch
        {
            // Ignore when running outside Widget Host
        }
    }

    private static CompactWidgetInfo GetOrCreateWidget(WidgetContext context, string? customState)
    {
        lock (SyncLock)
        {
            if (RunningWidgets.TryGetValue(context.Id, out var existing))
            {
                existing.Size = context.Size;
                return existing;
            }

            var config = new WidgetConfig();
            if (!string.IsNullOrWhiteSpace(customState))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<WidgetConfig>(customState);
                    if (parsed is not null) config = parsed;
                }
                catch
                {
                    // Use default config
                }
            }

            var created = new CompactWidgetInfo
            {
                WidgetId = context.Id,
                WidgetName = context.DefinitionId,
                Size = context.Size,
                Config = config
            };
            RunningWidgets[context.Id] = created;
            EmptyWidgetListEvent.Reset();
            return created;
        }
    }

    private void RefreshAllActiveWidgets()
    {
        List<string> activeIds;
        lock (SyncLock)
        {
            activeIds = RunningWidgets.Values
                .Where(w => w.IsActive && !w.InCustomization)
                .Select(w => w.WidgetId)
                .ToList();
        }

        foreach (var id in activeIds)
        {
            _ = UpdateWidgetAsync(id, preferCacheFirst: false);
        }
    }
}
