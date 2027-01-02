# The push relay (spec PSH §3.10). build.sh publishes it and builds this.
# The base has no shell and no package manager, and runs as user 1654. ASP.NET Core 10.0.16.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8
WORKDIR /app
COPY relay/ ./
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --start-interval=2s CMD ["dotnet", "Watchpoint.PushRelay.dll", "ready"]
ENTRYPOINT ["dotnet", "Watchpoint.PushRelay.dll"]
