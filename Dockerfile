# The RTSPtoWebRTC gateway (src/RTSPtoWebRTC.Server) with its web client.
#
#   docker build -t sharprtsptowebrtc .
#   docker run -p 8080:8080 -p 8189:8189/udp -p 3478:3478/udp -p 3478:3478/tcp -e PublicIPv4=<host IP the browsers reach> sharprtsptowebrtc
#
# See docker-compose.yml for the configuration. The release image, of the version of src/Directory.Build.props:
#   dotnet msbuild src/RTSPtoWebRTC.Server -t:DockerImage [-p:DockerPush=true]

# --- the runtime, without the app ---
# Chiseled Ubuntu: the .NET runtime and its few libraries, with no shell or package manager, so most Linux vulnerabilities
#  are in packages it doesn't have. Rebuild with --pull to pick up .NET and Ubuntu fixes.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled AS base
WORKDIR /app
# HTTP on 8080; put a reverse proxy with HTTPS in front of it beyond the local network, as Basic authentication sends the
#  passwords readable over plain HTTP. All the viewers' WebRTC media goes over the one UDP port 8189. The built-in TURN
#  server on 3478 (UDP and TCP) relays for the viewers that can't reach 8189 directly; Turn__Enabled=false turns it off.
#  The dev stage below repeats these: keep the two in step.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    UdpPort=8189 \
    Turn__Enabled=true
EXPOSE 8080/tcp 8189/udp 3478/udp 3478/tcp
# the image's unprivileged user
USER $APP_UID

# --- the web client ---
FROM node:22-alpine AS client
WORKDIR /client
COPY src/rtsptowebrtc.client/package.json src/rtsptowebrtc.client/package-lock.json ./
RUN npm ci
COPY src/rtsptowebrtc.client/ ./
RUN npm run build

# --- Visual Studio's fast mode: the runtime and the client, with the server's build output mounted into /app ---
# The full Ubuntu image of the same release as the chiseled one, as Visual Studio needs a shell in the container to start
#  and debug the app. The client lives outside /app, which the mount hides, and is served from there.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS dev
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    UdpPort=8189 \
    Turn__Enabled=true \
    ASPNETCORE_WEBROOT=/client
EXPOSE 8080/tcp 8189/udp 3478/udp 3478/tcp
USER $APP_UID
COPY --from=client /client/dist /client

# --- the server ---
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS server
# Release by default; Visual Studio passes Debug when it debugs in the container
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# the projects alone first, so that the restore stays cached while only the code changes
COPY src/Directory.Build.props ./
COPY src/SharpRTSPtoWebRTC/SharpRTSPtoWebRTC.csproj SharpRTSPtoWebRTC/
COPY src/RTSPtoWebRTC.Server/RTSPtoWebRTC.Server.csproj RTSPtoWebRTC.Server/
RUN dotnet restore RTSPtoWebRTC.Server/RTSPtoWebRTC.Server.csproj -p:BuildClient=false
COPY README.md /README.md
COPY src/SharpRTSPtoWebRTC/ SharpRTSPtoWebRTC/
COPY src/RTSPtoWebRTC.Server/ RTSPtoWebRTC.Server/
RUN dotnet publish RTSPtoWebRTC.Server/RTSPtoWebRTC.Server.csproj -c $BUILD_CONFIGURATION -f net11.0 -o /app --no-restore \
    -p:BuildClient=false -p:GeneratePackageOnBuild=false -p:UseAppHost=false

# --- the gateway ---
FROM base AS final
# the release's version, given by the DockerImage target of the server's project; dev of a build of its own
ARG VERSION=dev
LABEL org.opencontainers.image.title="SharpRTSPtoWebRTC" \
      org.opencontainers.image.description="An RTSP to WebRTC gateway in C#: H.264, H.265, AV1, VP9 and VP8 to the browser over WHEP, without transcoding the video" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.source="https://github.com/jimm98y/SharpRTSPtoWebRTC" \
      org.opencontainers.image.licenses="MIT"
COPY --from=server /app ./
COPY --from=client /client/dist ./wwwroot/
ENTRYPOINT ["dotnet", "RTSPtoWebRTC.Server.dll"]
