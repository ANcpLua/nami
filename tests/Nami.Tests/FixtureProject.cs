using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Xml.Linq;
using JetBrains.Annotations;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace Nami.Tests;

/// <summary>
///     A disposable .NET project outside the repository's import hierarchy, built or published with the pinned SDK:
///     what a test needs to see how the real compiler judges nami's sources. Each has a directory and a package
///     cache of its own, so tests that build one run side by side.
/// </summary>
[PublicAPI]
public sealed class FixtureProject : IAsyncDisposable
{
    private readonly List<FixtureProject> _projectReferences = [];
    private bool _disposed;

    public FixtureProject(string name)
    {
        // The framework this library is built for: a fixture judges nami's sources as nami's own build does.
        var built = typeof(FixtureProject).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
        Definition = new FixtureProjectDefinition(name, "net" + new FrameworkName(built).Version.ToString(2));
        DirectoryPath = Path.Combine(Environment.GetEnvironmentVariable("NAMI_FIXTURE_WORK_ROOT")
                                     ?? Path.GetTempPath(), "nami-fixture-" + Guid.NewGuid().ToString("N"));
        ProjectPath = Path.Combine(DirectoryPath, name + ".csproj");
    }

    public string DirectoryPath { get; }
    public string ProjectPath { get; }
    public FixtureProjectDefinition Definition { get; }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    public FixtureProject AddSource(string relativePath, string source)
    {
        Definition.AddSource(relativePath, source);
        return this;
    }

    public FixtureProject WithProperty(string name, string value)
    {
        Definition.WithProperty(name, value);
        return this;
    }

    public FixtureProject RecordProperties(params string[] names)
    {
        Definition.RecordProperties(names);
        return this;
    }

    public FixtureProject AddAssemblyReference(string path)
    {
        Definition.AddAssemblyReference(path);
        return this;
    }

    /// <inheritdoc cref="FixtureProjectDefinition.AddFrameworkReference" />
    public FixtureProject AddFrameworkReference(string name)
    {
        Definition.AddFrameworkReference(name);
        return this;
    }

    /// <summary>Adds a local NuGet feed mapped to packages matching <paramref name="pattern" />, alongside nuget.org.</summary>
    public FixtureProject AddPackageSource(string path, string pattern = "Nami.*")
    {
        Definition.AddPackageSource(path, pattern);
        return this;
    }

    /// <summary>Adds a package reference, restored into the project's own cache.</summary>
    public FixtureProject AddPackageReference(string id, string version)
    {
        Definition.AddPackageReference(id, version);
        return this;
    }

    /// <summary>References another fixture, which this project's build then writes, restores and builds with it.</summary>
    public FixtureProject AddProjectReference(FixtureProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        Definition.AddProjectReference(project.ProjectPath);
        _projectReferences.Add(project);
        return this;
    }

    /// <summary>Runs the analyzers and generators of a built assembly in the project's compilation.</summary>
    public FixtureProject AddAnalyzerReference(string path)
    {
        Definition.AddAnalyzerReference(path);
        return this;
    }

    public Task<FixtureBuildResult> BuildAsync(CancellationToken cancellationToken) =>
        RunAsync("build", false, cancellationToken);

    /// <summary>
    ///     Builds once more what lies on disk, without writing the project again: MSBuild compiles only the projects
    ///     a test has changed since.
    /// </summary>
    public Task<FixtureBuildResult> BuildAgainAsync(CancellationToken cancellationToken) =>
        RunAsync("build", false, cancellationToken, false);

    public Task<FixtureBuildResult> PublishAsync(bool nativeAot, CancellationToken cancellationToken) =>
        RunAsync("publish", nativeAot, cancellationToken);

    private async Task<FixtureBuildResult> RunAsync(string command, bool nativeAot, CancellationToken cancellationToken, bool materialize = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (materialize) Materialize();
        var output = Path.Combine(DirectoryPath, command == "publish" ? nativeAot ? "native" : "published" : "output");
        var start = new ProcessStartInfo(ChildProcess.DotnetHost) { WorkingDirectory = DirectoryPath };
        foreach (var argument in new[]
                 {
                     command, ProjectPath, "-p:Configuration=Release", "-m:1", "-nodeReuse:false",
                     "-p:UseSharedCompilation=false", "--output", output
                 })
            start.ArgumentList.Add(argument);
        if (command == "publish")
        {
            start.ArgumentList.Add("--runtime");
            start.ArgumentList.Add(RuntimeInformation.RuntimeIdentifier);
            start.ArgumentList.Add("-p:PublishAot=" + (nativeAot ? "true" : "false"));
        }

        // What a CI runner or the test host sets would change how the project builds.
        foreach (var key in start.Environment.Keys.Where(key => key is "CI" or "DOTNET_ENVIRONMENT"
                         || key.StartsWith("GITHUB", StringComparison.Ordinal)
                         || key.StartsWith("RUNNER_", StringComparison.Ordinal)
                         || key.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase))
                     .ToArray()) start.Environment[key] = "";
        start.Environment["NUGET_PACKAGES"] = Path.Combine(DirectoryPath, ".nuget", "packages");
        start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(DirectoryPath, ".nuget", "http");
        start.Environment["NUGET_SCRATCH"] = Path.Combine(DirectoryPath, ".nuget", "scratch");
        start.Environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(DirectoryPath, ".nuget", "plugins");
        var result = await ChildProcess.RunAsync(start, "generated fixture " + Definition.Name, cancellationToken)
            .ConfigureAwait(false);
        return new FixtureBuildResult(result.ExitCode, result.Output, result.Error, output, Definition.Name)
        {
            RecordedProperties = result.ExitCode == 0
                ? ReadRecordedProperties()
                : ImmutableDictionary<string, string>.Empty
        };
    }

    private void Materialize()
    {
        foreach (var project in _projectReferences) project.Materialize();
        Directory.CreateDirectory(DirectoryPath);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixture-global.json"),
            Path.Combine(DirectoryPath, "global.json"), true);
        // Empty imports of its own keep the project from reaching any Directory.Build file above it.
        new XDocument(new XElement("Project")).Save(Path.Combine(DirectoryPath, "Directory.Build.props"));
        new XDocument(new XElement("Project")).Save(Path.Combine(DirectoryPath, "Directory.Build.targets"));
        new XDocument(new XElement("Project")).Save(Path.Combine(DirectoryPath, "Directory.Packages.props"));
        Definition.ToNuGetConfigDocument().Save(Path.Combine(DirectoryPath, "NuGet.Config"));
        using (var collection = new ProjectCollection())
        using (var reader = Definition.ToProjectDocument().CreateReader())
            ProjectRootElement.Create(reader, collection).Save(ProjectPath, Encoding.UTF8);
        foreach (var (relativePath, source) in Definition.Sources)
        {
            var path = Path.Combine(DirectoryPath, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, source);
        }
    }

    private ImmutableDictionary<string, string> ReadRecordedProperties()
    {
        var file = Directory.EnumerateFiles(DirectoryPath, "fixture-properties.txt", SearchOption.AllDirectories)
            .SingleOrDefault();
        return file is null
            ? ImmutableDictionary<string, string>.Empty
            : File.ReadLines(file).Select(static line => line.Split('=', 2))
                .ToImmutableDictionary(static pair => pair[0], static pair => pair[1], StringComparer.Ordinal);
    }
}

/// <summary>
///     Compiler diagnostics and the output directory of one build. A class, not a record: nothing compares two
///     results, and a record would compare <see cref="RecordedProperties" /> by reference (Ward WD6002).
/// </summary>
[PublicAPI]
public sealed class FixtureBuildResult(
    int exitCode,
    string output,
    string error,
    string outputDirectory,
    string assemblyName)
{
    public int ExitCode { get; } = exitCode;

    public string Output { get; } = output;

    public string Error { get; } = error;

    public string OutputDirectory { get; } = outputDirectory;

    public string AssemblyName { get; } = assemblyName;

    public ImmutableDictionary<string, string> RecordedProperties { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    public string AssemblyPath => Path.Combine(OutputDirectory, AssemblyName + ".dll");

    public string NativePath => Path.Combine(OutputDirectory, AssemblyName);

    public string? GetRecordedProperty(string name) => RecordedProperties.GetValueOrDefault(name);
}
