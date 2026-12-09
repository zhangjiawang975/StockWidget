using System.Globalization;
using System.Text;
using System.Text.Json;
using Win11StockWidget.Models;

namespace Win11StockWidget.Services;

public sealed class StockQuoteService
{
    private readonly HttpClient _httpClient;

    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NVDA"] = "英伟达",
        ["AAPL"] = "苹果",
        ["MSFT"] = "微软",
        ["TSLA"] = "特斯拉",
        ["GOOGL"] = "谷歌",
        ["AMZN"] = "亚马逊",
        ["META"] = "Meta",
        ["600519.SS"] = "贵州茅台",
        ["300750.SZ"] = "宁德时代",
        ["000001.SZ"] = "平安银行",
        ["0700.HK"] = "腾讯控股",
        ["9988.HK"] = "阿里巴巴",
        ["1810.HK"] = "小米集团",
        ["3690.HK"] = "美团"
    };

    public StockQuoteService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    /// <summary>
    /// 智能补全用户输入的代码：
    /// 6位纯数字 -> 自动识别沪深(.SS/.SZ)；4-5位纯数字 -> 港股(.HK)；其余转大写美股代码。
    /// </summary>
    public static string NormalizeSymbol(string rawInput)
    {
        var s = rawInput.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;

        if (s.Length == 6 && s.All(char.IsDigit))
        {
            if (s.StartsWith('6') || s.StartsWith('9')) return $"{s}.SS";
            return $"{s}.SZ";
        }

        if ((s.Length == 4 || s.Length == 5) && s.All(char.IsDigit))
        {
            return $"{s.PadLeft(4, '0')}.HK";
        }

        return s;
    }

    /// <summary>
    /// 优先使用腾讯财经单次批量接口（1次HTTP请求拉取全部标的，避免5秒高频刷新触发Yahoo 429限流）；
    /// 未命中的标的再自动回退 Yahoo Finance。
    /// </summary>
    public async Task<List<StockQuote>> FetchQuotesAsync(IReadOnlyList<string> symbols, CancellationToken ct = default)
    {
        if (symbols.Count == 0) return new List<StockQuote>();

        var resultMap = new Dictionary<string, StockQuote>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var batchQuotes = await FetchBatchFromTencentAsync(symbols, ct);
            foreach (var kv in batchQuotes)
            {
                resultMap[kv.Key] = kv.Value;
            }
        }
        catch
        {
            // Batch fallback to Yahoo below
        }

        var missing = symbols.Where(s => !resultMap.ContainsKey(s)).ToList();
        if (missing.Count > 0)
        {
            var fallbackTasks = missing.Select(async sym =>
            {
                try
                {
                    var q = await FetchFromYahooAsync(sym, ct);
                    return (sym, q);
                }
                catch
                {
                    return (sym, (StockQuote?)null);
                }
            });

            foreach (var (sym, quote) in await Task.WhenAll(fallbackTasks))
            {
                if (quote is not null)
                {
                    resultMap[sym] = quote;
                }
            }
        }

        return symbols.Select(sym =>
            resultMap.TryGetValue(sym, out var q)
                ? q
                : new StockQuote
                {
                    Symbol = sym,
                    DisplayName = KnownNames.GetValueOrDefault(sym, sym),
                    Price = 0m,
                    ChangePercent = 0m,
                    CurrencySymbol = GuessCurrencySymbol(sym),
                    IsValid = false
                }).ToList();
    }

    private async Task<Dictionary<string, StockQuote>> FetchBatchFromTencentAsync(IReadOnlyList<string> symbols, CancellationToken ct)
    {
        var map = new Dictionary<string, StockQuote>(StringComparer.OrdinalIgnoreCase);
        var codeToSymbol = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var codes = new List<string>();

        foreach (var sym in symbols)
        {
            var qtCode = ToTencentCode(sym);
            if (!string.IsNullOrEmpty(qtCode) && codeToSymbol.TryAdd(qtCode, sym))
            {
                codes.Add(qtCode);
            }
        }

        if (codes.Count == 0) return map;

        var url = $"https://qt.gtimg.cn/q={string.Join(',', codes)}";
        using var resp = await _httpClient.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return map;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var text = Encoding.GetEncoding("GBK").GetString(bytes);

        foreach (var rawLine in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eqIdx = rawLine.IndexOf('=');
            int firstQuote = rawLine.IndexOf('"');
            int lastQuote = rawLine.LastIndexOf('"');
            if (eqIdx < 0 || firstQuote < 0 || lastQuote <= firstQuote) continue;

            var varName = rawLine[..eqIdx].Trim();
            const string prefix = "v_";
            int prefixIdx = varName.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (prefixIdx < 0) continue;

            var qtCode = varName[(prefixIdx + prefix.Length)..].Trim();
            if (!codeToSymbol.TryGetValue(qtCode, out var symbol)) continue;

            var fields = rawLine[(firstQuote + 1)..lastQuote].Split('~');
            if (fields.Length < 33) continue;

            if (!decimal.TryParse(fields[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var price) || price <= 0m)
                continue;
            if (!decimal.TryParse(fields[32], NumberStyles.Any, CultureInfo.InvariantCulture, out var pct))
                pct = 0m;

            map[symbol] = new StockQuote
            {
                Symbol = symbol,
                DisplayName = KnownNames.GetValueOrDefault(symbol, string.IsNullOrWhiteSpace(fields[1]) ? symbol : fields[1]),
                Price = price,
                ChangePercent = Math.Round(pct, 2),
                CurrencySymbol = GuessCurrencySymbol(symbol),
                IsValid = true
            };
        }

        return map;
    }

    private async Task<StockQuote?> FetchFromYahooAsync(string symbol, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&range=1d";
        using var resp = await _httpClient.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var result = doc.RootElement
            .GetProperty("chart")
            .GetProperty("result")[0];
        var meta = result.GetProperty("meta");

        decimal price = meta.GetProperty("regularMarketPrice").GetDecimal();
        decimal prevClose = meta.TryGetProperty("chartPreviousClose", out var prevProp)
            ? prevProp.GetDecimal()
            : price;

        decimal pct = prevClose > 0m ? ((price - prevClose) / prevClose) * 100m : 0m;
        string currency = meta.TryGetProperty("currency", out var curProp)
            ? MapCurrency(curProp.GetString())
            : GuessCurrencySymbol(symbol);

        string name = KnownNames.TryGetValue(symbol, out var cnName)
            ? cnName
            : (meta.TryGetProperty("shortName", out var sn) ? sn.GetString() ?? symbol : symbol);

        return new StockQuote
        {
            Symbol = symbol,
            DisplayName = name,
            Price = price,
            ChangePercent = Math.Round(pct, 2),
            CurrencySymbol = currency,
            IsValid = true
        };
    }

    private static string? ToTencentCode(string symbol)
    {
        if (symbol.EndsWith(".SS", StringComparison.OrdinalIgnoreCase))
            return "sh" + symbol[..^3];
        if (symbol.EndsWith(".SZ", StringComparison.OrdinalIgnoreCase))
            return "sz" + symbol[..^3];
        if (symbol.EndsWith(".HK", StringComparison.OrdinalIgnoreCase))
            return "hk" + symbol[..^3].PadLeft(5, '0');
        return "us" + symbol;
    }

    private static string MapCurrency(string? code) => code?.ToUpperInvariant() switch
    {
        "CNY" => "¥",
        "HKD" => "HK$",
        "USD" => "$",
        "JPY" => "¥",
        "EUR" => "€",
        _ => "$"
    };

    private static string GuessCurrencySymbol(string symbol)
    {
        if (symbol.EndsWith(".SS", StringComparison.OrdinalIgnoreCase) ||
            symbol.EndsWith(".SZ", StringComparison.OrdinalIgnoreCase))
            return "¥";
        if (symbol.EndsWith(".HK", StringComparison.OrdinalIgnoreCase))
            return "HK$";
        return "$";
    }
}
