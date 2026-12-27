# Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY TaiNgheVN.sln ./
COPY TaiNgheVN.Core/*.csproj TaiNgheVN.Core/
COPY TaiNgheVN.Infrastructure/*.csproj TaiNgheVN.Infrastructure/
COPY TaiNgheVN.Web/*.csproj TaiNgheVN.Web/
COPY TaiNgheVN.Tests/*.csproj TaiNgheVN.Tests/
RUN dotnet restore TaiNgheVN.sln
COPY . .
RUN dotnet publish TaiNgheVN.Web/TaiNgheVN.Web.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
# SQLite native lib + curl (cho HEALTHCHECK) + timezone VN
RUN apt-get update && apt-get install -y --no-install-recommends tzdata libsqlite3-0 curl \
    && cp /usr/share/zoneinfo/Asia/Ho_Chi_Minh /etc/localtime \
    && apt-get clean && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .
# Thư mục dữ liệu bền vững cho SQLite (gồm .db, -wal, -shm), DataProtection keys và uploads
RUN mkdir -p /app/data /app/keys /app/App_Data /app/wwwroot/user-uploads \
    && chown -R app:app /app/data /app/keys /app/App_Data /app/wwwroot/user-uploads
USER app
VOLUME ["/app/data", "/app/keys", "/app/wwwroot/user-uploads"]
EXPOSE 8080
ENV TZ=Asia/Ho_Chi_Minh
ENV ASPNETCORE_URLS=http://+:8080
ENV DatabaseProvider=Sqlite
ENV ConnectionStrings__DefaultConnection="Data Source=/app/data/TaiNgheVN.db"
ENV DataProtection__KeysPath=/app/keys
# Mobile JWT API (tùy chọn): truyền -e Jwt__Key=<secret >=32 ký tự> khi cần /api/auth/token + /api/orders.
# Thiếu/ngắn key: cả hai endpoint trả 503 JSON fail-closed (app vẫn khởi động bình thường, không còn 500 do thiếu scheme Bearer).
# SMTP bắt buộc ở Production (container mặc định ASPNETCORE_ENVIRONMENT=Production):
# truyền -e Email__Smtp__Username=... -e Email__Smtp__Password=... khi chạy container.
# Thiếu credentials app sẽ fail-fast khi khởi động, KHÔNG fallback ghi email/token/PII vào wwwroot/sent-emails.
ENV Email__Smtp__Host=smtp.gmail.com
ENV Email__Smtp__Port=587
ENV Email__Smtp__EnableSsl=true
# Container expose Kestrel trực tiếp: không tin X-Forwarded-For (ForwardedHeaders mặc định tắt).
# Khi đặt sau reverse proxy, truyền -e ForwardedHeaders__Enabled=true và KnownProxies/KnownNetworks tin cậy.
ENV ForwardedHeaders__Enabled=false
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://localhost:8080/health || exit 1
ENTRYPOINT ["dotnet", "TaiNgheVN.Web.dll"]
