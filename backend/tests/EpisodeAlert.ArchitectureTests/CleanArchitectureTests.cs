using System.Reflection;
using System.Xml.Linq;
using EpisodeAlert.API.Controllers;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Worker;
using NetArchTest.Rules;

namespace EpisodeAlert.ArchitectureTests;

public sealed class CleanArchitectureTests
{
    private static readonly Assembly Domain = typeof(Show).Assembly;
    private static readonly Assembly Application = typeof(IAppDbContext).Assembly;
    private static readonly Assembly Infrastructure = typeof(AppDbContext).Assembly;
    private static readonly Assembly Api = typeof(AuthController).Assembly;
    private static readonly Assembly Worker = typeof(WorkerJobs).Assembly;

    [Fact]
    public void Domain_Must_Not_Depend_On_Application_Infrastructure_Api_Or_Worker()
    {
        var result = Types.InAssembly(Domain)
            .ShouldNot()
            .HaveDependencyOnAny("EpisodeAlert.Application", "EpisodeAlert.Infrastructure", "EpisodeAlert.API", "EpisodeAlert.Worker")
            .GetResult();
        result.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Application_Must_Not_Depend_On_Infrastructure_Api_Or_Worker()
    {
        var result = Types.InAssembly(Application)
            .ShouldNot()
            .HaveDependencyOnAny("EpisodeAlert.Infrastructure", "EpisodeAlert.API", "EpisodeAlert.Worker", "Npgsql")
            .GetResult();
        result.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Infrastructure_Must_Not_Depend_On_Api_Or_Worker()
    {
        var result = Types.InAssembly(Infrastructure)
            .ShouldNot()
            .HaveDependencyOnAny("EpisodeAlert.API", "EpisodeAlert.Worker")
            .GetResult();
        result.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Api_Must_Not_Depend_On_Worker()
    {
        var result = Types.InAssembly(Api)
            .ShouldNot()
            .HaveDependencyOn("EpisodeAlert.Worker")
            .GetResult();
        result.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Worker_Must_Not_Depend_On_Api()
    {
        var result = Types.InAssembly(Worker)
            .ShouldNot()
            .HaveDependencyOn("EpisodeAlert.API")
            .GetResult();
        result.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Provider_Internal_Models_Must_Not_Be_Public()
    {
        var leaked = Types.InAssembly(Infrastructure)
            .That().ResideInNamespaceStartingWith("EpisodeAlert.Infrastructure.Providers")
            .And().DoNotImplementInterface(typeof(EpisodeAlert.Application.Providers.IShowProvider))
            .And().AreNotNested()
            .And().DoNotHaveName("RateLimitingHandler", "ProviderRateLimiterRegistry", "ProviderOptions", "TmdbOptions", "Text")
            .Should().NotBePublic()
            .GetResult();
        leaked.IsSuccessful.Should().BeTrue();
    }

    [Fact]
    public void Backend_Projects_Must_Pin_NuGet_Versions_Within_Compatible_DotNet10_Family()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EpisodeAlert.slnx")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("backend/EpisodeAlert.slnx must be reachable from the test binary directory");
        var csprojFiles = dir!.GetFiles("*.csproj", SearchOption.AllDirectories);
        csprojFiles.Should().NotBeEmpty();

        var dotNet10PatchVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in csprojFiles)
        {
            var doc = XDocument.Load(file.FullName);
            foreach (var pkg in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
            {
                var id = pkg.Attribute("Include")?.Value;
                var version = pkg.Attribute("Version")?.Value;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
                {
                    continue;
                }

                version.Should().NotContain("*", $"{file.Name} package '{id}' must pin an exact version");

                var isMicrosoftDotNetFamily =
                    id.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) ||
                    id.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
                    id.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal);

                if (isMicrosoftDotNetFamily)
                {
                    var parsed = Version.Parse(version.Split('-', 2)[0]);
                    parsed.Major.Should().Be(10, $"{file.Name} package '{id}' must stay on the .NET 10 major family");
                    if (parsed.Minor == 0)
                    {
                        dotNet10PatchVersions.Add($"{parsed.Major}.{parsed.Minor}.{parsed.Build}");
                    }
                }
            }
        }

        dotNet10PatchVersions.Should().ContainSingle(
            "all Microsoft.AspNetCore/EntityFrameworkCore/Extensions 10.0.x packages must share one consistent patch version");
    }

    [Fact]
    public void Non_Infrastructure_Assemblies_Must_Not_Depend_On_MailKit_Or_MimeKit()
    {
        foreach (var (name, assembly) in new[]
        {
            ("Domain", Domain),
            ("Application", Application),
            ("API", Api),
            ("Worker", Worker),
        })
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOnAny("MailKit", "MimeKit")
                .GetResult();
            result.IsSuccessful.Should().BeTrue($"{name} must remain decoupled from MailKit and MimeKit");
        }
    }
}
