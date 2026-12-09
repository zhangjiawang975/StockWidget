using Win11StockWidget.Com;

namespace Win11StockWidget;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        bool isComServer = args.Any(a =>
            string.Equals(a, "-RegisterProcessAsComServer", StringComparison.OrdinalIgnoreCase));

        if (!isComServer)
        {
            Console.WriteLine("自选股行情小组件提供程序已就绪。");
            Console.WriteLine("请通过 Windows 11 左下角小组件栏 (Win + W) -> 右上角 '+' 添加「自选股行情」。");
            return;
        }

        var factory = new WidgetProviderFactory<StockWidgetProvider>();
        uint cookie = ComServer.RegisterClassObject(
            typeof(StockWidgetProvider).GUID,
            factory);

        try
        {
            var runningEvent = StockWidgetProvider.GetEmptyWidgetListEvent();
            runningEvent.WaitOne();
        }
        finally
        {
            ComServer.RevokeClassObject(cookie);
        }
    }
}
