using System.Text.Json.Serialization;
using Microsoft.Windows.Widgets;

namespace Win11StockWidget.Models;

public sealed class WidgetConfig
{
    [JsonPropertyName("symbols")]
    public List<string> Symbols { get; set; } = new()
    {
        "NVDA",
        "AAPL",
        "TSLA",
        "600519.SS",
        "0700.HK",
        "MSFT",
        "300750.SZ"
    };

    /// <summary>
    /// true = 红涨绿跌 (A股习惯), false = 绿涨红跌 (美股习惯)
    /// </summary>
    [JsonPropertyName("redUpGreenDown")]
    public bool RedUpGreenDown { get; set; } = true;
}

public sealed class StockQuote
{
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal ChangePercent { get; set; }
    public string CurrencySymbol { get; set; } = "$";
    public bool IsValid { get; set; } = true;

    public string FormattedPrice => Price >= 1000m
        ? $"{CurrencySymbol}{Price:N2}"
        : $"{CurrencySymbol}{Price:F2}";

    public string FormattedChangePercent => ChangePercent > 0
        ? $"+{ChangePercent:F2}%"
        : $"{ChangePercent:F2}%";
}

public sealed class CompactWidgetInfo
{
    public string WidgetId { get; set; } = string.Empty;
    public string WidgetName { get; set; } = string.Empty;
    public WidgetSize Size { get; set; } = WidgetSize.Medium;
    public bool IsActive { get; set; }
    public bool InCustomization { get; set; }
    public int PageIndex { get; set; }
    public WidgetConfig Config { get; set; } = new();
    public string? StatusMessage { get; set; }
}
