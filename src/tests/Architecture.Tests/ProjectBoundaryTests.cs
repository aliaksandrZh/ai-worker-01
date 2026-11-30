using System.Xml.Linq;
using Xunit;

namespace PiAgent.Architecture.Tests;

/// <summary>
/// The central Persistence project owns the EF Core PostgreSQL provider and migrations.
/// Other modules may use EF Core APIs through their dependency on Persistence.
/// </summary>
public class ProjectBoundaryTests
{
    public static TheoryData<string> Modules => new()
    {
        "Events/PiAgent.Events.csproj",
        "Persistence/PiAgent.Persistence.csproj",
        "Orchestration/PiAgent.Orchestration.csproj",
        "GithubSync/PiAgent.GithubSync.csproj",
        "Publisher/PiAgent.Publisher.csproj",
        "RunWorker/PiAgent.RunWorker.csproj",
        "Hosts/AppHost/PiAgent.AppHost.csproj",
    };

    [Theory]
    [MemberData(nameof(Modules))]
    public void OnlyPersistenceOwnsEfProviderAndDesignTools(string projectPath)
    {
        var project = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "../../../../../", projectPath));

        var packages = project
            .Descendants(project.Root!.Name.Namespace + "PackageReference")
            .Select(r => (string?)r.Attribute("Include"))
            .ToList();
        var ownsPersistence = projectPath == "Persistence/PiAgent.Persistence.csproj";

        Assert.Equal(ownsPersistence, packages.Contains("Npgsql.EntityFrameworkCore.PostgreSQL"));
        Assert.Equal(ownsPersistence, packages.Contains("Microsoft.EntityFrameworkCore.Design"));
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Modules_DoNotReferenceEachOthersInternals(string projectPath)
    {
        var project = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "../../../../../", projectPath));

        var references = project
            .Descendants(project.Root!.Name.Namespace + "ProjectReference")
            .Select(r => r.Attribute("Include")?.Value)
            .OfType<string>()
            .Select(r => r.Replace('\\', '/'))
            .ToList();

        // AppHost wires everything; the modules must not reach sideways
        if (projectPath.Contains("AppHost"))
        {
            Assert.DoesNotContain(references, r => r!.Contains("Hosts/"));
            return;
        }

        Assert.DoesNotContain(references, r => r!.Contains("Orchestration/") && !projectPath.Contains("Orchestration"));
        Assert.DoesNotContain(references, r => r!.Contains("GithubSync/") && !projectPath.Contains("GithubSync"));
        Assert.DoesNotContain(references, r => r!.Contains("Publisher/") && !projectPath.Contains("Publisher"));
        Assert.DoesNotContain(references, r => r!.Contains("RunWorker/") && !projectPath.Contains("RunWorker"));
        Assert.DoesNotContain(references, r => r!.Contains("Hosts/"));
    }
}
