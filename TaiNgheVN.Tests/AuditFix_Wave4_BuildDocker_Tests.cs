using System.Text.RegularExpressions;
using System.Xml.Linq;
using TaiNgheVN.Web.Services;

namespace TaiNgheVN.Tests;

/// <summary>
/// Wave 4 build, Docker, and publish hygiene regressions:
/// - B1: address parsing/consistency must not depend on ambiguous Split overloads on .NET 8 SDK.
/// - B2: compose must pass required SMTP credentials; image must create/chown /app/App_Data.
/// - D5: sent-emails must be excluded from publish and broad build-context dirs from Docker context.
/// </summary>
public class AuditFix_Wave4_BuildDocker_Tests
{
    private static string ResolveLocationsJsonPath()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "Data", "vn-locations.json");
        if (File.Exists(baseDir)) return baseDir;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "TaiNgheVN.Web", "Data", "vn-locations.json");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("vn-locations.json not found for tests.");
    }

    private static string ResolveRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"{relativePath} not found from test output directory.");
    }

    private static (VnLocationsService Service, VnProvinceDto Province, VnDistrictDto District) LoadHcmQuan1()
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var province = svc.MatchProvince("TP.HCM");
        Assert.NotNull(province);
        var district = svc.MatchDistrict(province!, "Quận 1");
        Assert.NotNull(district);
        return (svc, province!, district!);
    }

    [Theory]
    [InlineData("123 Lê Lợi, Phường Bến Nghé, Quận 1, TP.HCM")]
    [InlineData("123 Lê Lợi; Phường Bến Nghé; Quận 1; TP.HCM")]
    [InlineData("123 Lê Lợi\nPhường Bến Nghé\nQuận 1\nTP.HCM")]
    public void IsAddressConsistent_AcceptsConsistentAddressWithCommaSemicolonOrNewline(string address)
    {
        var (svc, province, district) = LoadHcmQuan1();
        Assert.True(svc.IsAddressConsistent(province, district, address));
    }

    [Theory]
    [InlineData("123 Lê Lợi, Tỉnh Hà Giang")]
    [InlineData("123 Lê Lợi; Tỉnh Hà Giang")]
    [InlineData("123 Lê Lợi\nTỉnh Hà Giang")]
    public void IsAddressConsistent_RejectsConflictingProvinceWithCommaSemicolonOrNewline(string address)
    {
        var (svc, province, district) = LoadHcmQuan1();
        Assert.False(svc.IsAddressConsistent(province, district, address));
    }

    [Theory]
    [InlineData("123 Lê Lợi, Quận Tân Phú, TP.HCM")]
    [InlineData("123 Lê Lợi; Quận Tân Phú; TP.HCM")]
    [InlineData("123 Lê Lợi\nQuận Tân Phú\nTP.HCM")]
    public void IsAddressConsistent_RejectsConflictingDistrictWithCommaSemicolonOrNewline(string address)
    {
        var (svc, province, district) = LoadHcmQuan1();
        Assert.False(svc.IsAddressConsistent(province, district, address));
    }

    [Theory]
    [InlineData("45 Lê Lợi, Q.3, TP.HCM")]
    [InlineData("45 Lê Lợi; Q.3; TP.HCM")]
    [InlineData("45 Lê Lợi\nQ.3\nTP.HCM")]
    public void ParseAddress_ParsesDetailDistrictProvinceWithCommaSemicolonOrNewline(string raw)
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var parsed = svc.ParseAddress(raw);

        Assert.NotNull(parsed);
        Assert.Equal("45 Lê Lợi", parsed!.Detail);
        Assert.Equal("Quận 3", parsed.DistrictName);
        Assert.Equal("Thành phố Hồ Chí Minh", parsed.ProvinceName);
        Assert.Null(parsed.Ward);
    }

    [Theory]
    [InlineData("45 Lê Lợi, Phường Bến Nghé, Quận 1, TP.HCM")]
    [InlineData("45 Lê Lợi; Phường Bến Nghé; Quận 1; TP.HCM")]
    [InlineData("45 Lê Lợi\nPhường Bến Nghé\nQuận 1\nTP.HCM")]
    public void ParseAddress_ParsesWardDistrictProvinceWithCommaSemicolonOrNewline(string raw)
    {
        var svc = new VnLocationsService(ResolveLocationsJsonPath());
        var parsed = svc.ParseAddress(raw);

        Assert.NotNull(parsed);
        Assert.Equal("45 Lê Lợi", parsed!.Detail);
        Assert.Equal("Phường Bến Nghé", parsed.Ward);
        Assert.Equal("Quận 1", parsed.DistrictName);
        Assert.Equal("Thành phố Hồ Chí Minh", parsed.ProvinceName);
    }

    [Fact]
    public void WebCsproj_RemovesSentEmailsFromContent()
    {
        var csprojPath = ResolveRepoFile(Path.Combine("TaiNgheVN.Web", "TaiNgheVN.Web.csproj"));
        var doc = XDocument.Load(csprojPath);

        var contentRemove = doc.Descendants("Content")
            .Any(e => string.Equals((string?)e.Attribute("Remove"), @"wwwroot\sent-emails\**", StringComparison.OrdinalIgnoreCase));

        Assert.True(contentRemove, "TaiNgheVN.Web.csproj must remove wwwroot\\sent-emails\\** from Content.");
    }

    [Fact]
    public void DockerCompose_DeclaresRequiredSmtpCredentialEnvVars()
    {
        var compose = File.ReadAllText(ResolveRepoFile("docker-compose.yml"));

        Assert.Contains(
            "Email__Smtp__Username=${Email__Smtp__Username:?Set Email__Smtp__Username}",
            compose,
            StringComparison.Ordinal);
        Assert.Contains(
            "Email__Smtp__Password=${Email__Smtp__Password:?Set Email__Smtp__Password}",
            compose,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Dockerfile_CreatesAndChownsAppDataDirectoryForNonRootUser()
    {
        var dockerfile = File.ReadAllText(ResolveRepoFile("Dockerfile"));
        var normalized = Regex.Replace(dockerfile, @"\\\r?\n", " ");

        Assert.Matches(@"mkdir\s+-p\b[^\r\n]*/app/App_Data", normalized);
        Assert.Matches(@"chown\s+-R\s+app:app\b[^\r\n]*/app/App_Data", normalized);
        Assert.Contains("USER app", normalized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("secret/")]
    [InlineData(".agents/")]
    [InlineData(".sim-lanes/")]
    [InlineData("test-results/")]
    [InlineData("docs/reviews/")]
    public void Dockerignore_ExcludesBroadBuildContextDirectories(string entry)
    {
        var lines = File.ReadAllLines(ResolveRepoFile(".dockerignore"))
            .Select(l => l.Trim())
            .ToArray();

        Assert.Contains(entry, lines);
    }
}
