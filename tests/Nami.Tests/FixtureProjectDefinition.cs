using System.Collections.ObjectModel;
using System.Xml;
using System.Xml.Linq;
using JetBrains.Annotations;

namespace Nami.Tests;

/// <summary>An in-memory project document; configuring or inspecting it performs no file-system operations.</summary>
[PublicAPI]
public sealed class FixtureProjectDefinition
{
    private readonly List<string> _analyzers = [];
    private readonly List<string> _imports = [];
    private readonly SortedDictionary<string, string> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _properties = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _recordedProperties = new(StringComparer.Ordinal);
    private readonly List<string> _references = [];
    private readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal);

    public FixtureProjectDefinition(string name, string targetFramework)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFramework);
        if (!char.IsLetter(name[0]) || name.Any(character =>
                !char.IsLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("The fixture name must be a simple assembly name starting with a letter.",
                nameof(name));
        }

        Name = name;
        Sources = new ReadOnlyDictionary<string, string>(_sources);
        Properties = new ReadOnlyDictionary<string, string>(_properties);
        _properties.Add("TargetFramework", targetFramework);
        _properties.Add("OutputType", "Exe");
        _properties.Add("ImplicitUsings", "enable");
        _properties.Add("Nullable", "enable");
        _properties.Add("TreatWarningsAsErrors", "true");
        _properties.Add("JsonSerializerIsReflectionEnabledByDefault", "false");
    }

    public string Name { get; }
    public IReadOnlyDictionary<string, string> Sources { get; }
    public IReadOnlyDictionary<string, string> Properties { get; }

    public FixtureProjectDefinition AddSource(string relativePath, string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _sources.Add(NormalizeSourcePath(relativePath), source);
        return this;
    }

    public FixtureProjectDefinition WithProperty(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _properties[XmlConvert.VerifyNCName(name)] = value;
        return this;
    }

    public FixtureProjectDefinition RecordProperties(params string[] propertyNames)
    {
        ArgumentNullException.ThrowIfNull(propertyNames);
        foreach (var name in propertyNames) _recordedProperties.Add(XmlConvert.VerifyNCName(name));
        return this;
    }

    public FixtureProjectDefinition AddAssemblyReference(string path)
    {
        _references.Add(Path.GetFullPath(path));
        return this;
    }

    public FixtureProjectDefinition AddAnalyzerReference(string path)
    {
        _analyzers.Add(Path.GetFullPath(path));
        return this;
    }

    /// <summary>A props file the project imports first, as it would a package's <c>build/</c> file.</summary>
    public FixtureProjectDefinition AddImport(string path)
    {
        _imports.Add(Path.GetFullPath(path));
        return this;
    }

    /// <summary>A package the project restores from nuget.org into its own cache, as an application does.</summary>
    public FixtureProjectDefinition AddPackageReference(string id, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _packages[id] = version;
        return this;
    }

    public XDocument ToProjectDocument()
    {
        return new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            _imports.Select(path => new XElement("Import", new XAttribute("Project", path))),
            new XElement("PropertyGroup", _properties.Select(property => new XElement(property.Key, property.Value))),
            new XElement("ItemGroup", _references.Select(path => new XElement("Reference",
                new XAttribute("Include", Path.GetFileNameWithoutExtension(path)), new XElement("HintPath", path)))),
            _packages.Count == 0
                ? null
                : new XElement("ItemGroup", _packages.Select(package => new XElement("PackageReference",
                    new XAttribute("Include", package.Key), new XAttribute("Version", package.Value)))),
            _analyzers.Count == 0
                ? null
                : new XElement("ItemGroup",
                    _analyzers.Select(path => new XElement("Analyzer", new XAttribute("Include", path)))),
            RecordedPropertiesTarget()));
    }

    private XElement? RecordedPropertiesTarget()
    {
        if (_recordedProperties.Count == 0) return null;
        const string File = "$(IntermediateOutputPath)fixture-properties.txt";
        return new XElement("Target", new XAttribute("Name", "_RecordFixtureProperties"),
            new XAttribute("AfterTargets", "Build"),
            new XElement("ItemGroup", _recordedProperties.Select(name => new XElement("_FixtureProperty",
                new XAttribute("Include", name), new XElement("Value", "$(" + name + ")")))),
            new XElement("WriteLinesToFile", new XAttribute("File", File),
                new XAttribute("Lines", "@(_FixtureProperty->'%(Identity)=%(Value)')"),
                new XAttribute("Overwrite", "true")));
    }

    internal static string NormalizeSourcePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = path.Replace('\\', '/');
        if (Path.IsPathRooted(path) || normalized.Contains(':')
                                    || normalized.Split('/').Any(segment => segment is "" or "." or "..")
                                    || !normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A fixture source must be a relative C# path without traversal.", nameof(path));
        return normalized;
    }
}
