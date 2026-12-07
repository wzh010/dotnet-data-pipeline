# Two stages, because the build tools have no business being in a container that only
# makes outbound HTTP requests. SDK 8 pinned to the same major as the TargetFramework.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Restored against the project files alone: the layer cache then survives every source
# edit that does not change a dependency, which is most of them.
COPY ["ScrapePipeline.sln", "./"]
COPY ["src/ScrapePipeline.Core/ScrapePipeline.Core.csproj", "src/ScrapePipeline.Core/"]
COPY ["src/ScrapePipeline.Http/ScrapePipeline.Http.csproj", "src/ScrapePipeline.Http/"]
COPY ["src/ScrapePipeline.Web/ScrapePipeline.Web.csproj", "src/ScrapePipeline.Web/"]
COPY ["src/ScrapePipeline.Storage/ScrapePipeline.Storage.csproj", "src/ScrapePipeline.Storage/"]
COPY ["src/ScrapePipeline.Worker/ScrapePipeline.Worker.csproj", "src/ScrapePipeline.Worker/"]
RUN dotnet restore "src/ScrapePipeline.Worker/ScrapePipeline.Worker.csproj"

COPY src/ src/
COPY samples/ samples/
RUN dotnet publish "src/ScrapePipeline.Worker/ScrapePipeline.Worker.csproj" \
      -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app

# The dotnet runtime images ship as root only, so the unprivileged user is ours to create.
RUN groupadd --system app \
    && useradd --system --gid app --home /app --shell /usr/sbin/nologin app \
    && mkdir -p /app/data /app/out \
    && chown -R app:app /app

# SQLite needs a directory it can write WAL sidecars into, and the run ledger has to survive
# the container. Both are volumes so a restart resumes instead of starting over.
VOLUME ["/app/data", "/app/out"]

COPY --from=build --chown=app:app /app/publish ./

# Not root: a crawler is the one process in the fleet that an operator should least trust
# with write access to the host filesystem.
USER app

ENV crawler__Database=/app/data/scrape.db \
    crawler__ExportCsv=/app/out/books.csv \
    crawler__ExportJson=/app/out/books.json

ENTRYPOINT ["dotnet", "ScrapePipeline.Worker.dll"]
