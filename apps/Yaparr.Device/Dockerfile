# The always-on device (docs/headless.md). Build from the root of the repository:
#   docker build -f apps/Yaparr.Device/Dockerfile -t yaparr-device .
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
ARG VERSION=1.0.0
WORKDIR /source
COPY . .
RUN arch=$([ "$TARGETARCH" = "amd64" ] && echo x64 || echo "$TARGETARCH") \
    && dotnet publish apps/Yaparr.Device -c Release -r linux-$arch --self-contained false -p:Version=$VERSION -o /out \
    && mkdir /empty

FROM mcr.microsoft.com/dotnet/runtime:10.0
LABEL org.opencontainers.image.title="Yaparr device" \
      org.opencontainers.image.description="An always-on device of your Yaparr account" \
      org.opencontainers.image.licenses="GPL-3.0-or-later"
WORKDIR /app
COPY --from=build /out .
# The profile: the account key and the history. A volume made empty takes the owner given here (1654 is the image's "app" user). Nothing is run in this
# stage, so an image for another processor is built without emulating it.
COPY --from=build --chown=1654:1654 /empty /data
VOLUME /data
ENV YAPARR_DATA=/data
USER $APP_UID
ENTRYPOINT ["dotnet", "Yaparr.Device.dll"]
