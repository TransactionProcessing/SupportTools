using NLog;
using NLog.Config;
using NLog.Targets;
using Shouldly;
using Xunit;

namespace CentralLogging.Tests.Forwarder;

public sealed class ForwarderNLogConfigurationTests
{
    [Fact]
    public void Published_configuration_writes_structured_information_to_daily_file()
    {
        String directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using LogFactory factory = new();
            XmlLoggingConfiguration configuration = new(Path.Combine(AppContext.BaseDirectory, "NLog.config"), factory);
            configuration.Variables["traceDirectory"] = directory;
            configuration.FindTargetByName<ConsoleTarget>("console").ShouldNotBeNull();
            configuration.FindTargetByName<FileTarget>("file").ShouldNotBeNull();
            factory.Configuration = configuration;
            Logger logger = factory.GetLogger("CentralLogging.Forwarder.LogForwarderWorker");
            logger.Debug("Hidden scan");
            logger.Info("Forwarded {EventCount} events", 3);
            factory.Flush();

            String[] files = Directory.GetFiles(directory, "central-logging-forwarder-*.log");
            files.Length.ShouldBe(1);
            using FileStream stream = new(files[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using StreamReader reader = new(stream);
            String contents = reader.ReadToEnd();
            contents.ShouldContain("Forwarded 3 events");
            contents.ShouldContain("EventCount");
            contents.ShouldNotContain("Hidden scan");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
