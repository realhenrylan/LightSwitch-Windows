using LightSwitch.Core;
using Xunit;

namespace LightSwitch.Tests;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 4 && string.Equals(args[0], "--child-log-test", StringComparison.Ordinal))
        {
            var path = args[1];
            var tag = args[2];
            var count = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
            Log.Initialize(path, tag);
            for (var i = 0; i < count; i++)
            {
                Log.Info($"child-message-{i:D3}");
            }

            return 0;
        }

        return TestRunner.Run(typeof(Program));
    }
}
