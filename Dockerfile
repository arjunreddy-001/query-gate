FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY DbAccessManager.csproj ./
RUN dotnet restore DbAccessManager.csproj
COPY . ./
RUN dotnet publish DbAccessManager.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
USER root
RUN mkdir -p /var/query-gate/keys && chown -R $APP_UID:$APP_UID /var/query-gate
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
RUN chmod 755 /usr/local/bin/docker-entrypoint.sh
COPY --from=build /app/publish ./
ENV DOTNET_GCServer=0 \
    DOTNET_GCConserveMemory=9
USER $APP_UID
EXPOSE 5176
ENTRYPOINT ["docker-entrypoint.sh"]
