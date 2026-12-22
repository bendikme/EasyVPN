using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace EasyVPN;

/// <summary>Windows Installer: runs msiexec, and says what is installed.</summary>
public static class Msi
{
    /// <summary>Installed, and Windows wants a restart to finish.</summary>
    public const int RestartRequired = 3010;
    public const int RestartInitiated = 1641;

    private const int AnotherIsRunning = 1618;
    private const int Local = 3;
    private const int MoreData = 234;

    private static readonly TimeSpan TryAgain = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim One = new(1, 1);

    /// <summary>
    /// Runs msiexec and returns its exit code. Windows installs one thing at a time, and a service
    /// starts while its own installer is still at it: this waits for the other to finish, up to ten minutes.
    /// </summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        await One.WaitAsync(ct);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("msiexec did not start.");
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != AnotherIsRunning || attempt == 40) return process.ExitCode;
                await Task.Delay(TryAgain, ct);
            }
        }
        finally
        {
            One.Release();
        }
    }

    /// <summary>The product installed with that upgrade code, whatever its version; null for none.</summary>
    public static string? FindProduct(string upgradeCode)
    {
        var product = new StringBuilder(39);
        return MsiEnumRelatedProductsW(upgradeCode, 0, 0, product) == 0 ? product.ToString() : null;
    }

    public static Version? VersionOf(string product)
    {
        var length = 64;
        var value = new StringBuilder(length);
        return MsiGetProductInfoW(product, "VersionString", value, ref length) == 0 && Version.TryParse(value.ToString(), out var version) ? version : null;
    }

    /// <summary>The product's features that are installed.</summary>
    public static IReadOnlyList<string> FeaturesOf(string product)
    {
        var features = new List<string>();
        for (var i = 0; ; i++)
        {
            // MAX_FEATURE_CHARS is 38.
            var feature = new StringBuilder(39);
            var parent = new StringBuilder(39);
            var result = MsiEnumFeaturesW(product, i, feature, parent);
            if (result == MoreData) continue;
            if (result != 0) return features;
            if (MsiQueryFeatureStateW(product, feature.ToString()) == Local) features.Add(feature.ToString());
        }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumRelatedProductsW(string upgradeCode, int reserved, int index, StringBuilder product);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiGetProductInfoW(string product, string property, StringBuilder value, ref int length);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumFeaturesW(string product, int index, StringBuilder feature, StringBuilder parent);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryFeatureStateW(string product, string feature);
}
