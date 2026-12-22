# Dedicated server image for ARM64 Linux. The build context is a packaged server folder:
#
#   tools/export-release.sh linux-dedicated-arm64
#   tools/package.sh --no-zip linux-dedicated-arm64
#   docker build -f tools/docker/dedicated.Dockerfile -t vortexarena-dedicated dist/linux-dedicated-arm64
#
# .github/workflows/server-image-arm64.yml does this and tests the result. How to run it: docs/DEDICATED-SERVER.md.

# The .NET runtime itself comes with the export. This image adds only the system libraries it needs.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
# GitHub's registry shows the image on this repository's page because of this label.
LABEL org.opencontainers.image.source="https://github.com/VortexFPS/VortexArena" \
      org.opencontainers.image.description="Vortex Arena dedicated server, ARM64 Linux"

WORKDIR /opt/vortexarena
COPY . .
RUN install -d -o 10001 -g 10001 /var/lib/vortexarena

# server.cfg, bans and logs live here: mount a volume on it to keep them.
ENV XDG_DATA_HOME=/var/lib/vortexarena VORTEX_USERDIR=/var/lib/vortexarena
USER 10001:10001
# 26000 is the game. 26001 answers the server browser and rcon.
EXPOSE 26000/udp 26001/udp
ENTRYPOINT ["./vortexarena-dedicated.arm64", "--headless", "--dedicated"]
CMD ["stormkeep"]
