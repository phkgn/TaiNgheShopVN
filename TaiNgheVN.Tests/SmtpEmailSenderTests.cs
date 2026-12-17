using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Infrastructure.Services;
using Xunit;

namespace TaiNgheVN.Tests;

public class SmtpEmailSenderTests
{
    [Fact]
    public void SmtpEmailOptions_IsConfigured_FalseWhenMissingCredentials()
    {
        var opts = new SmtpEmailOptions();
        Assert.False(opts.IsConfigured);

        opts.Username = "shop@gmail.com";
        Assert.False(opts.IsConfigured);

        opts.Password = "abcd efgh ijkl mnop";
        Assert.True(opts.IsConfigured);
        Assert.Equal("abcdefghijklmnop", opts.NormalizedPassword);
        Assert.Equal("shop@gmail.com", opts.EffectiveFromEmail);
    }

    [Fact]
    public async Task SmtpEmailSender_FallsBackToLocalFile_WhenUnconfigured()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tainghevn-mail-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new StubWebHostEnvironment(tempRoot);
            var local = new LocalFileEmailSender(env, NullLogger<LocalFileEmailSender>.Instance);
            var smtp = new SmtpEmailSender(
                Options.Create(new SmtpEmailOptions()),
                local,
                NullLogger<SmtpEmailSender>.Instance);

            await smtp.SendEmailAsync("user@example.com", "Reset Test", "<p>Link reset</p>");

            var sentDir = Path.Combine(tempRoot, "sent-emails");
            Assert.True(Directory.Exists(sentDir));
            var files = Directory.GetFiles(sentDir, "*.html");
            Assert.Single(files);
            var html = await File.ReadAllTextAsync(files[0]);
            Assert.Contains("user@example.com", html);
            Assert.Contains("Link reset", html);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string webRootPath) => WebRootPath = webRootPath;
        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
