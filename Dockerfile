FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG PROJECT=DevConsole
WORKDIR /src

COPY . ./
RUN dotnet publish "${PROJECT}/${PROJECT}.csproj" -c Release -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
ARG PROJECT=DevConsole
ENV ENTRYPOINT_DLL="${PROJECT}.dll"
WORKDIR /app
COPY --from=build /app/out ./

ENTRYPOINT ["sh", "-c", "exec dotnet \"/app/${ENTRYPOINT_DLL}\""]
