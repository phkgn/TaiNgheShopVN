using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Single source of truth for trusted reverse-proxy headers and the client-IP rate-limit partition key.
/// - ForwardedHeaders is opt-in (default false for direct Kestrel / docker-compose).
/// - When enabled, at least one explicit KnownProxies / KnownNetworks entry is required (fail-closed).
/// - Rate limiting partitions on Connection.RemoteIpAddress, which is only rewritten by
///   ForwardedHeadersMiddleware when the immediate peer is a configured trusted proxy.
///   Raw X-Forwarded-For headers are never read here.
/// </summary>
public static class ClientIpSecurity
{
    public const string SectionName = "ForwardedHeaders";
    public const string UnknownClientIp = "unknown";
    public const int MaxForwardLimit = 10;

    /// <summary>
    /// Loads and validates ForwardedHeaders options from configuration.
    /// Returns null when disabled (secure default: X-Forwarded-For is ignored).
    /// Throws InvalidOperationException at startup when Enabled=true but the trusted proxy/network list is
    /// missing, empty, or invalid, so misconfiguration never silently trusts arbitrary peers.
    /// </summary>
    public static ForwardedHeadersOptions? LoadForwardedHeadersOptions(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue("Enabled", false))
        {
            return null;
        }

        var forwardLimit = section.GetValue("ForwardLimit", 1);
        if (forwardLimit < 1 || forwardLimit > MaxForwardLimit)
        {
            throw new InvalidOperationException(
                $"ForwardedHeaders:ForwardLimit phải nằm trong khoảng 1..{MaxForwardLimit}. Không cho phép cấu hình vô hạn/không hợp lệ.");
        }

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = forwardLimit
        };

        // Never keep framework defaults (loopback) or cleared-to-trust-all lists: only explicit config is trusted.
        options.KnownProxies.Clear();
        options.KnownNetworks.Clear();

        var proxyEntries = section.GetSection("KnownProxies").Get<string[]>() ?? Array.Empty<string>();
        foreach (var raw in proxyEntries)
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value) || !IPAddress.TryParse(value, out var proxyAddress))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownProxies chứa giá trị không hợp lệ '{raw}'. " +
                    "Chỉ chấp nhận địa chỉ IP cụ thể của reverse proxy tin cậy.");
            }
            options.KnownProxies.Add(Normalize(proxyAddress));
        }

        var networkEntries = section.GetSection("KnownNetworks").Get<string[]>() ?? Array.Empty<string>();
        foreach (var raw in networkEntries)
        {
            var value = raw?.Trim();
            if (string.IsNullOrEmpty(value) || !TryParseNetwork(value, out var network))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:KnownNetworks chứa giá trị không hợp lệ '{raw}'. " +
                    "Định dạng bắt buộc là CIDR chuẩn <IP mạng>/<prefixLength> (ví dụ 172.18.0.0/16 hoặc fd00::/8).");
            }
            options.KnownNetworks.Add(network);
        }

        if (options.KnownProxies.Count == 0 && options.KnownNetworks.Count == 0)
        {
            throw new InvalidOperationException(
                "ForwardedHeaders:Enabled=true nhưng chưa khai báo KnownProxies/KnownNetworks tin cậy. " +
                "Từ chối tin X-Forwarded-For từ mọi peer (fail-closed). Hãy khai báo tối thiểu một proxy/network " +
                "của reverse proxy hoặc đặt ForwardedHeaders:Enabled=false nếu Kestrel phơi trực tiếp.");
        }

        return options;
    }

    /// <summary>
    /// Registers ForwardedHeadersOptions when enabled. Returns true when the pipeline must call UseForwardedHeaders().
    /// Validation happens immediately so invalid configuration fails startup.
    /// </summary>
    public static bool ConfigureForwardedHeaders(IServiceCollection services, IConfiguration configuration)
    {
        var options = LoadForwardedHeadersOptions(configuration);
        if (options is null)
        {
            // Neutralize framework auto-enabled ForwardedHeadersMiddleware
            // (ASPNETCORE_FORWARDEDHEADERS_ENABLED=true / FORWARDEDHEADERS_ENABLED=true):
            // an explicit None + empty trust lists keeps any auto-registered middleware inert.
            services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.None;
                o.KnownProxies.Clear();
                o.KnownNetworks.Clear();
            });
            return false;
        }

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = options.ForwardedHeaders;
            o.ForwardLimit = options.ForwardLimit;
            o.KnownProxies.Clear();
            foreach (var proxy in options.KnownProxies)
            {
                o.KnownProxies.Add(proxy);
            }
            o.KnownNetworks.Clear();
            foreach (var network in options.KnownNetworks)
            {
                o.KnownNetworks.Add(network);
            }
        });
        return true;
    }

    /// <summary>
    /// Rate-limit partition key. Uses the resolved Connection.RemoteIpAddress (rewritten by
    /// ForwardedHeadersMiddleware only for configured trusted proxies before UseRateLimiter runs).
    /// </summary>
    public static string ResolveClientIp(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        return ip is null ? UnknownClientIp : Normalize(ip).ToString();
    }

    /// <summary>
    /// Partition key cho các rate-limit policy của AI Chat: ưu tiên UserId khi request đã
    /// được xác thực (chạy sau UseAuthentication), nếu không thì fallback về client IP.
    /// </summary>
    public static string ResolveAiPartitionKey(HttpContext http)
    {
        var user = http.User;
        if (user?.Identity?.IsAuthenticated == true)
        {
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(userId))
                userId = user.FindFirstValue("sub");
            if (!string.IsNullOrWhiteSpace(userId))
                return $"user:{userId.Trim()}";
        }

        return $"ip:{ResolveClientIp(http)}";
    }

    public static void ConfigureRateLimiter(RateLimiterOptions options, IConfiguration configuration)
    {
        var rateLimitingEnabled = configuration.GetValue("RateLimiting:Enabled", true);
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (ctx, ct) =>
        {
            ctx.HttpContext.Response.ContentType = "application/json; charset=utf-8";
            await ctx.HttpContext.Response.WriteAsync(
                """{"success":false,"message":"Bạn thao tác quá nhanh. Vui lòng thử lại sau ít phút."}""", ct);
        };

        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            return RateLimitPartition.GetFixedWindowLimiter(ResolveClientIp(http), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 200,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        });

        options.AddPolicy("auth", http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            return RateLimitPartition.GetFixedWindowLimiter($"auth:{ResolveClientIp(http)}", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        });

        options.AddPolicy("checkout", http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            return RateLimitPartition.GetFixedWindowLimiter($"checkout:{ResolveClientIp(http)}", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 15,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        });

        // ISSUE-PAYMENT-010: read-only status poll has its own per-IP limit so Success-page
        // polling cannot flood the controller.
        options.AddPolicy("payment-poll", http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            return RateLimitPartition.GetFixedWindowLimiter($"payment-poll:{ResolveClientIp(http)}", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        });

        // AI Chat: 20 lượt/phút cho mỗi user (fallback IP) và tối đa 2 request đồng thời.
        // ASP.NET Core chỉ cho phép một EnableRateLimitingAttribute trên mỗi endpoint (AllowMultiple=false),
        // nên policy "ai-chat" áp dụng đồng thời cả cửa sổ cố định lẫn giới hạn đồng thời.
        options.AddPolicy("ai-chat", http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            var partitionKey = ResolveAiPartitionKey(http);
            // Đặt ConcurrencyLimiter trước FixedWindowRateLimiter để request bị từ chối do bấm đúp
            // (vượt 2 request đồng thời) không đốt mất hạn mức 20 lượt/phút.
            return RateLimitPartition.Get(partitionKey, _ => new CombinedRateLimiter(
                new ConcurrencyLimiter(new ConcurrencyLimiterOptions
                {
                    PermitLimit = 2,
                    QueueLimit = 0
                }),
                new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                })));
        });

        options.AddPolicy("ai-chat-concurrency", http =>
        {
            if (!rateLimitingEnabled) return RateLimitPartition.GetNoLimiter("disabled");
            return RateLimitPartition.GetConcurrencyLimiter(ResolveAiPartitionKey(http), _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 2,
                QueueLimit = 0
            });
        });
    }

    /// <summary>
    /// Ghép hai RateLimiter độc lập (ví dụ fixed-window + concurrency) cho một partition.
    /// Lease chỉ được cấp khi cả hai limiter đều cấp; giải phóng cả hai khi lease bị dispose.
    /// </summary>
    private sealed class CombinedRateLimiter : RateLimiter
    {
        private readonly RateLimiter _first;
        private readonly RateLimiter _second;

        public CombinedRateLimiter(RateLimiter first, RateLimiter second)
        {
            _first = first ?? throw new ArgumentNullException(nameof(first));
            _second = second ?? throw new ArgumentNullException(nameof(second));
        }

        public override TimeSpan? IdleDuration
        {
            get
            {
                var d1 = _first.IdleDuration;
                var d2 = _second.IdleDuration;
                if (d1 is null || d2 is null)
                    return null;
                return d1.Value < d2.Value ? d1.Value : d2.Value;
            }
        }

        public override RateLimiterStatistics? GetStatistics() => null;

        protected override RateLimitLease AttemptAcquireCore(int permitCount)
        {
            var firstLease = _first.AttemptAcquire(permitCount);
            if (!firstLease.IsAcquired)
                return firstLease;

            var secondLease = _second.AttemptAcquire(permitCount);
            if (secondLease.IsAcquired)
                return new CombinedLease(firstLease, secondLease);

            firstLease.Dispose();
            return secondLease;
        }

        protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
        {
            var firstLease = await _first.AcquireAsync(permitCount, cancellationToken);
            if (!firstLease.IsAcquired)
                return firstLease;

            var secondLease = await _second.AcquireAsync(permitCount, cancellationToken);
            if (secondLease.IsAcquired)
                return new CombinedLease(firstLease, secondLease);

            firstLease.Dispose();
            return secondLease;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _first.Dispose();
                _second.Dispose();
            }

            base.Dispose(disposing);
        }

        private sealed class CombinedLease : RateLimitLease
        {
            private readonly RateLimitLease _first;
            private readonly RateLimitLease _second;
            private bool _disposed;

            public CombinedLease(RateLimitLease first, RateLimitLease second)
            {
                _first = first;
                _second = second;
            }

            public override bool IsAcquired => _first.IsAcquired && _second.IsAcquired;

            public override IEnumerable<string> MetadataNames =>
                _first.MetadataNames.Concat(_second.MetadataNames).Distinct(StringComparer.Ordinal);

            public override bool TryGetMetadata(string metadataName, out object? metadata)
            {
                if (_first.TryGetMetadata(metadataName, out metadata))
                    return true;
                return _second.TryGetMetadata(metadataName, out metadata);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    _first.Dispose();
                    _second.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    private static bool TryParseNetwork(string value, out Microsoft.AspNetCore.HttpOverrides.IPNetwork network)
    {
        network = null!;
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1)
        {
            return false;
        }

        if (!IPAddress.TryParse(value[..slash], out var prefix))
        {
            return false;
        }
        if (!int.TryParse(value[(slash + 1)..], out var prefixLength))
        {
            return false;
        }

        prefix = Normalize(prefix);
        var maxPrefix = prefix.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        // Reject prefixLength 0 (0.0.0.0/0, ::/0): that would trust every peer and break fail-closed.
        if (prefixLength < 1 || prefixLength > maxPrefix)
        {
            return false;
        }

        // Fail-closed: require canonical network address (host bits must be zero), e.g. 172.18.0.0/16.
        var bytes = prefix.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;
        if (fullBytes < bytes.Length)
        {
            if (remainingBits > 0)
            {
                // Host bits are the low (8 - remainingBits) bits of the boundary byte.
                var hostMask = (byte)(0xFF >> remainingBits);
                if ((bytes[fullBytes] & hostMask) != 0)
                {
                    return false;
                }
                for (var i = fullBytes + 1; i < bytes.Length; i++)
                {
                    if (bytes[i] != 0) return false;
                }
            }
            else
            {
                for (var i = fullBytes; i < bytes.Length; i++)
                {
                    if (bytes[i] != 0) return false;
                }
            }
        }

        network = new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefix, prefixLength);
        return true;
    }
}
