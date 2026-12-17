using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace CentralLogging.Api.Hosting;

public static class CentralLoggingListener
{
    public const Int32 DefaultPort = 7100;

    public static void Configure(KestrelServerOptions options, Int32 port) =>
        options.ListenAnyIP(port, listener => listener.UseHttps());
}
