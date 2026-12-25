# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY global.json NuGet.config Directory.Build.props Directory.Packages.props ./
COPY src/Mahjong.Core/Mahjong.Core.csproj src/Mahjong.Core/
COPY src/Mahjong.Session/Mahjong.Session.csproj src/Mahjong.Session/
COPY src/Mahjong.Server/Mahjong.Server.csproj src/Mahjong.Server/
RUN dotnet restore -a "$TARGETARCH" src/Mahjong.Server/Mahjong.Server.csproj

COPY src/Mahjong.Core/ src/Mahjong.Core/
COPY src/Mahjong.Session/ src/Mahjong.Session/
COPY src/Mahjong.Server/ src/Mahjong.Server/
RUN dotnet publish -a "$TARGETARCH" src/Mahjong.Server/Mahjong.Server.csproj -c Release --no-restore -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish ./
COPY content/*.json /app/content/
COPY content/tables/ /app/content/tables/

ENV MAHJONG_CONTENT_DIR=/app/content \
    MAHJONG_REPLAY_DIR=/app/replays \
    MAHJONG_HTTP_PORT=8080 \
    MAHJONG_TCP_PORT=9000 \
    MAHJONG_REPLAY_RETENTION=30 \
    MAHJONG_MAX_ROOMS=64 \
    MAHJONG_LOG_LEVEL=info

VOLUME ["/app/replays"]
EXPOSE 8080 9000

ENTRYPOINT ["dotnet", "Mahjong.Server.dll", "--serve"]
