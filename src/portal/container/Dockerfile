# The two programs of the licensing portal (spec LPT §10.1). build.sh publishes them and builds both targets.
# The base has no shell and no package manager, and runs as user 1654. ASP.NET Core 10.0.16.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra@sha256:d423e62cc92855b5bfcd0ddde7d03d11731d5e689ec82f7e93a1756302a400a8 AS base
WORKDIR /app
# /data belongs to the program, and a new volume takes that over.
COPY --chown=1654:1654 --chmod=700 container/data /data

FROM base AS portal
COPY portal/ ./
ENV Portal__KeysFolder=/data
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --start-interval=2s CMD ["dotnet", "Watchpoint.Portal.dll", "ready"]
ENTRYPOINT ["dotnet", "Watchpoint.Portal.dll"]

FROM base AS signer
COPY signer/ ./
# The signer has a port of its own and none of the base's.
ENV Signer__SignatureFile=/data/signatures.jsonl ASPNETCORE_HTTP_PORTS=
EXPOSE 8443
HEALTHCHECK --interval=30s --timeout=10s --start-period=60s --start-interval=2s CMD ["dotnet", "Watchpoint.Portal.Signer.dll", "ready"]
ENTRYPOINT ["dotnet", "Watchpoint.Portal.Signer.dll"]
