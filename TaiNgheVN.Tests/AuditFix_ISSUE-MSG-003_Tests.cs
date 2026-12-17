using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaiNgheVN.Infrastructure.Services;
using Xunit;

namespace TaiNgheVN.Tests;

public class AuditFix_ISSUE_MSG_003_Tests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string webRootPath, string environmentName)
        {
            WebRootPath = webRootPath;
            EnvironmentName = environmentName;
        }

        public string ApplicationName { get; set; } = "TaiNgheVN.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; }
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static void AssertNoLocalEmailFilesWritten(string webRoot)
    {
        var sentDir = Path.Combine(webRoot, "sent-emails");
        if (!Directory.Exists(sentDir))
            return;

        var entries = Directory.GetFiles(sentDir, "*", SearchOption.AllDirectories);
        Assert.True(entries.Length == 0,
            $"Expected no local email files outside Development/Testing, but found: {string.Join(", ", entries)}");
    }

    private static string CreateTempWebRoot()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tainghevn-msg003-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        return tempRoot;
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task UnconfiguredSmtp_OutsideDevelopmentOrTesting_FailsClosed_WithoutWritingTokenOrPii(string environmentName)
    {
        var tempRoot = CreateTempWebRoot();
        try
        {
            const string recipient = "victim@example.com";
            const string token = "SECRET-RESET-TOKEN-9f8e7d";
            var body = $"<p>Xin chào {recipient}</p><a href=\"https://tainghe.vn/Account/ResetPassword?email={recipient}&code={token}\">Reset</a>";

            var env = new StubWebHostEnvironment(tempRoot, environmentName);
            var local = new LocalFileEmailSender(env, NullLogger<LocalFileEmailSender>.Instance);
            var logger = new CapturingLogger<SmtpEmailSender>();
            var smtp = new SmtpEmailSender(
                Options.Create(new SmtpEmailOptions()),
                local,
                logger);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => smtp.SendEmailAsync(recipient, "Đặt lại mật khẩu tài khoản TaiNgheVN", body));

            Assert.Contains("Email:Smtp", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(recipient, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, ex.Message, StringComparison.Ordinal);

            AssertNoLocalEmailFilesWritten(tempRoot);
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(recipient, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(token, StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task LocalFileEmailSender_DirectCall_OutsideDevelopmentOrTesting_FailsClosed_WithoutWritingTokenOrPii(string environmentName)
    {
        var tempRoot = CreateTempWebRoot();
        try
        {
            const string recipient = "direct@example.com";
            const string token = "SECRET-CONFIRM-TOKEN-112233";
            var body = $"<p>{recipient}</p><a href=\"https://tainghe.vn/Account/ConfirmEmail?code={token}\">Confirm</a>";

            var env = new StubWebHostEnvironment(tempRoot, environmentName);
            var local = new LocalFileEmailSender(env, NullLogger<LocalFileEmailSender>.Instance);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => local.SendEmailAsync(recipient, "Xác thực email tài khoản TaiNgheVN", body));

            Assert.Contains("Development", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(recipient, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, ex.Message, StringComparison.Ordinal);

            AssertNoLocalEmailFilesWritten(tempRoot);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task UnconfiguredSmtp_InDevelopmentOrTesting_StillFallsBackToLocalFile(string environmentName)
    {
        var tempRoot = CreateTempWebRoot();
        try
        {
            const string recipient = "dev@example.com";
            const string token = "DEV-RESET-TOKEN-445566";
            var body = $"<p>{recipient}</p><p>Link reset {token}</p>";

            var env = new StubWebHostEnvironment(tempRoot, environmentName);
            var local = new LocalFileEmailSender(env, NullLogger<LocalFileEmailSender>.Instance);
            var logger = new CapturingLogger<SmtpEmailSender>();
            var smtp = new SmtpEmailSender(
                Options.Create(new SmtpEmailOptions()),
                local,
                logger);

            await smtp.SendEmailAsync(recipient, "Reset Test", body);

            var sentDir = Path.Combine(tempRoot, "sent-emails");
            Assert.True(Directory.Exists(sentDir));
            var files = Directory.GetFiles(sentDir, "*.html");
            Assert.Single(files);
            var html = await File.ReadAllTextAsync(files[0]);
            Assert.Contains(recipient, html);
            Assert.Contains(token, html);
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(recipient, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
