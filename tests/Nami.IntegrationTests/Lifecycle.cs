namespace Nami.IntegrationTests;

// Both seen with MSTest.Sdk 4.5.3 on 2026-12-17: MSTEST0016 asks a class of assembly fixtures without tests to be
// static, and MSTest source generation rejects a static [TestClass] (AOTSG0001).
#pragma warning disable MSTEST0016 // Source generation needs this fixture class to be an instance class.
[TestClass]
public sealed class TelemetryLifecycle
#pragma warning restore MSTEST0016
{
    internal static HttpClient Http { get; } = new();

    [AssemblyCleanup]
    public static void CloseAssembly()
    {
        Http.Dispose();
    }
}
