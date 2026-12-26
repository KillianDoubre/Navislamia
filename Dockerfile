FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG PROJECT=DevConsole
WORKDIR /src

COPY . ./
# ReadyToRun: compiled ahead, the server starts about a third faster. The runtime still recompiles what is hot.
RUN dotnet publish "${PROJECT}/${PROJECT}.csproj" -c Release -r linux-x64 --no-self-contained -p:PublishReadyToRun=true -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
ARG PROJECT=DevConsole
ENV ENTRYPOINT_DLL="${PROJECT}.dll"
WORKDIR /app
# The game server backs the databases up with pg_dump, of the version of the server in docker-compose.yml at least.
RUN if [ "$PROJECT" = DevConsole ]; then \
        apt-get update \
        && apt-get install -y --no-install-recommends ca-certificates postgresql-common \
        && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y \
        && apt-get install -y --no-install-recommends postgresql-client-18 \
        && rm -rf /var/lib/apt/lists/*; \
    fi
COPY --from=build /app/out ./

ENTRYPOINT ["sh", "-c", "exec dotnet \"/app/${ENTRYPOINT_DLL}\""]
