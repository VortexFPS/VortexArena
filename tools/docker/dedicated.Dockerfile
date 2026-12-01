FROM mcr.microsoft.com/dotnet/runtime-deps:8.0-noble

WORKDIR /opt/vortexarena
COPY . .
RUN install -d -o 10001 -g 10001 /var/lib/vortexarena

ENV XDG_DATA_HOME=/var/lib/vortexarena VORTEX_USERDIR=/var/lib/vortexarena VORTEX_NO_MASTER_QUERY=1
USER 10001:10001
EXPOSE 26000/udp
ENTRYPOINT ["./vortexarena-dedicated.arm64", "--headless", "--dedicated"]
CMD ["stormkeep"]
