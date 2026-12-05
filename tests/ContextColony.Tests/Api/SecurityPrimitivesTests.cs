using System.Text;
using ContextColony.Api.Validation;
using ContextColony.Mcp.Security;

namespace ContextColony.Tests.Api;

public class ApiKeyTests
{
    [Fact]
    public void Generated_keys_have_expected_format()
    {
        var key = ApiKeys.Generate();
        Assert.StartsWith("cc_", key);
        Assert.Equal(43, key.Length);
        Assert.All(key[3..], c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_', $"unexpected char {c}"));
        Assert.True(ApiKeys.IsWellFormed(key));
    }

    [Fact]
    public void Generated_keys_are_unique()
    {
        var keys = Enumerable.Range(0, 500).Select(_ => ApiKeys.Generate()).ToHashSet();
        Assert.Equal(500, keys.Count);
    }

    [Fact]
    public void Hash_is_deterministic_lowercase_sha256_hex()
    {
        var key = ApiKeys.Generate();
        var hash = ApiKeys.Hash(key);
        Assert.Equal(hash, ApiKeys.Hash(key));
        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.NotEqual(hash, ApiKeys.Hash(ApiKeys.Generate()));
        // Known vector: SHA-256("abc")
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ApiKeys.Hash("abc"));
    }

    [Fact]
    public void Display_prefix_is_first_ten_characters()
    {
        var key = ApiKeys.Generate();
        Assert.Equal(key[..10], ApiKeys.DisplayPrefix(key));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cc_short")]
    [InlineData("xx_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("cc_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!")]
    [InlineData("cc_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Malformed_keys_are_rejected(string? key) => Assert.False(ApiKeys.IsWellFormed(key));
}

public class WebhookSignatureTests
{
    private const string Secret = "s3cr3t-webhook";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","after":"abc"}""");

    [Fact]
    public void Valid_github_signature_is_accepted()
    {
        var header = WebhookSignatures.ComputeGitHubSignature(Secret, Body);
        Assert.StartsWith("sha256=", header);
        Assert.True(WebhookSignatures.VerifyGitHub(Secret, Body, header));
        Assert.True(WebhookSignatures.VerifyGitHub(Secret, Body, header.ToUpperInvariant().Replace("SHA256=", "sha256=")));
    }

    [Fact]
    public void Known_github_vector()
    {
        // Example from GitHub docs: secret "It's a Secret to Everybody", payload "Hello, World!"
        var sig = WebhookSignatures.ComputeGitHubSignature("It's a Secret to Everybody", Encoding.UTF8.GetBytes("Hello, World!"));
        Assert.Equal("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17", sig);
    }

    [Fact]
    public void Tampered_body_is_rejected()
    {
        var header = WebhookSignatures.ComputeGitHubSignature(Secret, Body);
        var tampered = Encoding.UTF8.GetBytes("""{"ref":"refs/heads/main","after":"evil"}""");
        Assert.False(WebhookSignatures.VerifyGitHub(Secret, tampered, header));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha1=abcdef")]
    [InlineData("sha256=not-hex")]
    [InlineData("sha256=00")]
    public void Missing_or_malformed_signatures_are_rejected(string? header) =>
        Assert.False(WebhookSignatures.VerifyGitHub(Secret, Body, header));

    [Fact]
    public void Wrong_secret_is_rejected()
    {
        var header = WebhookSignatures.ComputeGitHubSignature("other", Body);
        Assert.False(WebhookSignatures.VerifyGitHub(Secret, Body, header));
    }

    [Fact]
    public void Shared_secret_comparison()
    {
        Assert.True(WebhookSignatures.SecretEquals(Secret, Secret));
        Assert.False(WebhookSignatures.SecretEquals(Secret, Secret + "x"));
        Assert.False(WebhookSignatures.SecretEquals(Secret, null));
        Assert.False(WebhookSignatures.SecretEquals("", ""));
    }

    [Fact]
    public void Basic_auth_password_is_extracted()
    {
        var header = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("azure:pa:ss"));
        Assert.Equal("pa:ss", WebhookSignatures.BasicAuthPassword(header));
        Assert.Null(WebhookSignatures.BasicAuthPassword("Basic !!!notbase64"));
        Assert.Null(WebhookSignatures.BasicAuthPassword("Bearer x"));
        Assert.Null(WebhookSignatures.BasicAuthPassword(null));
    }

    [Fact]
    public void Generated_secrets_are_url_safe_and_random()
    {
        var a = WebhookSignatures.GenerateSecret();
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a);
        Assert.NotEqual(a, WebhookSignatures.GenerateSecret());
    }
}

public class LocalPathValidatorTests
{
    private static readonly string[] Roots = ["/repos"];

    [Theory]
    [InlineData("/repos/orders-api", "/repos/orders-api")]
    [InlineData("/repos/team/catalog-service/", "/repos/team/catalog-service")]
    [InlineData("/repos", "/repos")]
    public void Paths_under_allowed_roots_are_accepted(string input, string expected)
    {
        Assert.True(LocalPathValidator.TryValidate(input, Roots, out var normalized, out var error), error);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData("/repos/../etc/passwd")]
    [InlineData("/repos/a/../../data")]
    [InlineData("/repos/./x")]
    [InlineData("/repos2/x")]
    [InlineData("/reposx")]
    [InlineData("/etc")]
    [InlineData("/data/repos/x")]
    [InlineData("repos/x")]
    [InlineData("../repos/x")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("/repos/a\0b")]
    public void Paths_outside_roots_or_with_traversal_are_rejected(string? input)
    {
        Assert.False(LocalPathValidator.TryValidate(input, Roots, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Multiple_roots_are_supported()
    {
        Assert.True(LocalPathValidator.TryValidate("/srv/code/app", ["/repos", "/srv/code"], out var n, out _));
        Assert.Equal("/srv/code/app", n);
    }

    [Fact]
    public void Default_root_is_repos()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        Assert.Equal(["/repos"], LocalPathValidator.GetAllowedRoots(config));
    }
}

public class InputValidatorTests
{
    [Theory]
    [InlineData("main")]
    [InlineData("release/1.2")]
    [InlineData("feature/ABC-123_x")]
    public void Valid_branches(string branch)
    {
        var v = new Validator();
        v.Branch("branch", branch);
        Assert.True(v.IsValid);
    }

    [Theory]
    [InlineData("--upload-pack=evil")]
    [InlineData("-x")]
    [InlineData("a..b")]
    [InlineData("main;rm -rf /")]
    [InlineData("main lock")]
    [InlineData("x.lock")]
    [InlineData("HEAD~1")]
    public void Dangerous_branches_are_rejected(string branch)
    {
        var v = new Validator();
        v.Branch("branch", branch);
        Assert.False(v.IsValid);
    }

    [Theory]
    [InlineData("https://github.com/acme/orders.git", true)]
    [InlineData("http://gitea.local/acme/orders", true)]
    [InlineData("https://user:token@github.com/acme/orders.git", false)]
    [InlineData("file:///etc", false)]
    [InlineData("ssh://git@github.com/acme/x.git", false)]
    [InlineData("/repos/x", false)]
    [InlineData("not a url", false)]
    public void Remote_urls(string url, bool valid)
    {
        var v = new Validator();
        v.RemoteUrl("source", url);
        Assert.Equal(valid, v.IsValid);
    }

    [Theory]
    [InlineData("orders-api", true)]
    [InlineData("Orders API", true)]
    [InlineData("svc.v2_x", true)]
    [InlineData("../evil", false)]
    [InlineData("a/b", false)]
    [InlineData("-dash", false)]
    [InlineData("", false)]
    public void Repository_names(string name, bool valid)
    {
        var v = new Validator();
        v.RepositoryName("name", name);
        Assert.Equal(valid, v.IsValid);
    }

    [Fact]
    public void Slugs_are_url_safe()
    {
        Assert.Equal("acme-platform", Slug.From("  Acme Platform!! "));
        Assert.Equal("workspace", Slug.From("!!!"));
    }
}
