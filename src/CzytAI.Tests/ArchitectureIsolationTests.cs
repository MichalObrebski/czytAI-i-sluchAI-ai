using System.IO;
using System.Xml.Linq;
using Xunit;

namespace CzytAI.Tests;

public sealed class ArchitectureIsolationTests {
    private static string FindSrcDirectory() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null) {
            string candidate = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(candidate)
                && File.Exists(Path.Combine(candidate, "CzytAI.Contracts", "CzytAI.Contracts.csproj"))) {
                return candidate;
            }

            if (dir.Name.Equals("src", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(dir.FullName, "CzytAI.Contracts", "CzytAI.Contracts.csproj"))) {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate 'src' directory from test base directory.");
    }

    private static (IReadOnlyList<string> ProjectRefs, IReadOnlyList<string> PackageRefs) ReadReferences(string csprojPath) {
        XDocument doc = XDocument.Load(csprojPath);
        List<string> projectRefs = [.. doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .Where(v => !string.IsNullOrWhiteSpace(v))];
        List<string> packageRefs = [.. doc.Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .Where(v => !string.IsNullOrWhiteSpace(v))];
        return (projectRefs, packageRefs);
    }

    [Fact]
    public void Contracts_HasZeroProjectOrPackageDependencies() {
        string src = FindSrcDirectory();
        (IReadOnlyList<string> projectRefs, IReadOnlyList<string> packageRefs) =
            ReadReferences(Path.Combine(src, "CzytAI.Contracts", "CzytAI.Contracts.csproj"));

        Assert.Empty(projectRefs);
        Assert.Empty(packageRefs);
    }

    [Theory]
    [InlineData("CzytAI.Core")]
    [InlineData("CzytAI.Music.Spotify")]
    public void CoreAndSpotify_ReferenceContractsProjectOnly(string projectName) {
        string src = FindSrcDirectory();
        (IReadOnlyList<string> projectRefs, _) =
            ReadReferences(Path.Combine(src, projectName, $"{projectName}.csproj"));

        string singleRef = Assert.Single(projectRefs);
        Assert.EndsWith("CzytAI.Contracts.csproj", singleRef, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UiShared_HasZeroProjectOrPackageDependencies() {
        string src = FindSrcDirectory();
        (IReadOnlyList<string> projectRefs, IReadOnlyList<string> packageRefs) =
            ReadReferences(Path.Combine(src, "CzytAI.Ui.Shared", "CzytAI.Ui.Shared.csproj"));

        Assert.Empty(projectRefs);
        Assert.Empty(packageRefs);
    }

    [Fact]
    public void PdfReader_HasZeroAgentCoreOrSpotifyReferences() {
        string src = FindSrcDirectory();
        (IReadOnlyList<string> projectRefs, IReadOnlyList<string> packageRefs) =
            ReadReferences(Path.Combine(src, "CzytAI.PdfReader", "CzytAI.PdfReader.csproj"));

        Assert.DoesNotContain(projectRefs, p =>
            p.Contains("CzytAI.Core", StringComparison.OrdinalIgnoreCase)
            || p.Contains("CzytAI.AgentApp", StringComparison.OrdinalIgnoreCase)
            || p.Contains("CzytAI.Music.Spotify", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(packageRefs, p =>
            p.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase)
            || p.Contains("Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AgentApp_WhenPresent_HasZeroPdfOrPdfiumReferences() {
        string src = FindSrcDirectory();
        string agentAppCsproj = Path.Combine(src, "CzytAI.AgentApp", "CzytAI.AgentApp.csproj");
        if (!File.Exists(agentAppCsproj)) {
            // M4A may land after test project creation; Gate 1 runs after M4A lands.
            return;
        }

        (IReadOnlyList<string> projectRefs, IReadOnlyList<string> packageRefs) = ReadReferences(agentAppCsproj);

        Assert.DoesNotContain(projectRefs, p => p.Contains("CzytAI.PdfReader", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(packageRefs, p => p.Contains("PDFium", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void IpcProjects_DoNotUseAspNetCoreOrHttpListener() {
        string src = FindSrcDirectory();

        string hostSource = File.ReadAllText(Path.Combine(src, "CzytAI.Core", "Ipc", "RemoteEnvironmentHost.cs"));
        string clientSource = File.ReadAllText(Path.Combine(src, "CzytAI.PdfReader", "Ipc", "WebSocketEnvironmentClient.cs"));

        Assert.DoesNotContain("HttpListener", hostSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore", hostSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpListener", clientSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore", clientSource, StringComparison.Ordinal);
    }
}
