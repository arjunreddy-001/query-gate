FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG APP_VERSION=0.1.0-dev
ARG GIT_SHA=dev
WORKDIR /src
COPY DbAccessManager.csproj ./
RUN dotnet restore DbAccessManager.csproj
COPY . ./
RUN dotnet publish DbAccessManager.csproj -c Release -o /app/publish \
    -p:Version=${APP_VERSION} \
    -p:InformationalVersion=${APP_VERSION}+${GIT_SHA}

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG APP_VERSION=0.1.0-dev
ARG GIT_SHA=dev
LABEL org.opencontainers.image.title="Query Gate" \
      org.opencontainers.image.description="Governed multi-engine SQL workspace and access manager" \
      org.opencontainers.image.source="https://github.com/arjunreddy-001/query-gate" \
      org.opencontainers.image.version="${APP_VERSION}" \
      org.opencontainers.image.revision="${GIT_SHA}"
WORKDIR /app
USER root
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /var/query-gate/keys && chown -R $APP_UID:$APP_UID /var/query-gate
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod 755 /usr/local/bin/docker-entrypoint.sh
COPY --from=build /app/publish ./
ENV DOTNET_GCServer=0 \
    DOTNET_GCConserveMemory=9
USER $APP_UID
EXPOSE 5176
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=4 CMD curl -fsS http://localhost:5176/health || exit 1
ENTRYPOINT ["docker-entrypoint.sh"]
