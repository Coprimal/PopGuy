using Uno.UI.Hosting;

namespace PopGuy.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var smoke = args.Contains("--smoke");
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new HelloApp(smoke))
            .UseX11()
            .Build();
        host.Run();
    }
}
