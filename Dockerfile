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
# SQLite cần thư viện native + timezone VN
RUN apt-get update && apt-get install -y --no-install-recommends tzdata libsqlite3-0 \
    && cp /usr/share/zoneinfo/Asia/Ho_Chi_Minh /etc/localtime \
    && apt-get clean && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .
# DB + uploads persist qua volume
VOLUME ["/app/TaiNgheVN.db", "/app/wwwroot/user-uploads"]
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENV DatabaseProvider=Sqlite
ENTRYPOINT ["dotnet", "TaiNgheVN.Web.dll"]
