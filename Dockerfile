ARG HTTP_PORT=8080
ARG HTTPS_PORT=8443
ARG MAX_FILE_SIZE_BYTES=104857600
ARG CERT_DIR=/etc/tls
ARG UPLOAD_DIR=/uploads
ARG DOTNET_RUNNING_IN_CONTAINER=true
ARG VERSION=0.0.1
ARG APP_USER=app
ARG APP_UID=1000
ARG APP_GID=1000
ARG ELASTICSEARCH_URI=http://localhost:9200
ARG ELASTIC_INDEX_PREFIX=logs-taskengine

# Runtime image
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
ARG HTTP_PORT
ARG HTTPS_PORT
ARG MAX_FILE_SIZE_BYTES
ARG CERT_DIR
ARG UPLOAD_DIR
ARG DOTNET_RUNNING_IN_CONTAINER
ARG VERSION

LABEL org.opencontainers.image.version=$VERSION
LABEL org.opencontainers.image.source="https://your.repo/TaskEngine"

WORKDIR /app
ENV DOTNET_RUNNING_IN_CONTAINER=${DOTNET_RUNNING_IN_CONTAINER}
ENV HTTP_PORT=${HTTP_PORT}
ENV HTTPS_PORT=${HTTPS_PORT}
ENV MAX_FILE_SIZE_BYTES=${MAX_FILE_SIZE_BYTES}
ENV CERT_DIR=${CERT_DIR}
ENV UPLOAD_DIR=${UPLOAD_DIR}
EXPOSE ${HTTP_PORT}
EXPOSE ${HTTPS_PORT}
STOPSIGNAL SIGTERM

# Build image
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["TaskEngine.csproj", "./"]
RUN dotnet restore "TaskEngine.csproj"
COPY . .
WORKDIR "/src/."
RUN dotnet build "TaskEngine.csproj" -c Release -o /app/build

# Publish stage with trimming and ready-to-run optimizations
FROM build AS publish
# NOTE: Trim and single-file can reduce size but may require testing for reflection/native dependencies.
# Uncomment or adjust the /p: flags below after validating your app.
RUN dotnet publish "TaskEngine.csproj" \
    -c Release \
    -r linux-x64 \
    --self-contained false \
    -o /app/publish \
    /p:PublishTrimmed=false \
    /p:PublishReadyToRun=true \
    /p:PublishSingleFile=false \
    /p:UseAppHost=false


# Final runtime image
FROM base AS final
ARG APP_USER
ARG APP_UID
ARG APP_GID
WORKDIR /app

COPY --from=publish /app/publish .

# Create a non-root user and upload directory
RUN set -eux; groupadd -g ${APP_GID} ${APP_USER} || true; \
 useradd -u ${APP_UID} -g ${APP_GID} -s /sbin/nologin -M ${APP_USER} || true; \
 chown -R ${APP_USER}:${APP_USER} /app
 #&& chown -R ${APP_USER}:${APP_USER} ${UPLOAD_DIR} /app
#&& mkdir -p ${UPLOAD_DIR}; chmod 0755 ${UPLOAD_DIR} \

# Switch to non-root user
USER ${APP_USER}

# Healthcheck (adjust path/port if needed)
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD curl -f http://localhost:${HTTP_PORT}/health/ready || exit 1

ENTRYPOINT ["dotnet", "TaskEngine.dll"]
