FROM alpine:3.21
ARG APP_VERSION=0.1.0-dev
LABEL org.opencontainers.image.title="Query Gate Updater Sidecar" \
      org.opencontainers.image.source="https://github.com/arjunreddy-001/query-gate" \
      org.opencontainers.image.version="${APP_VERSION}"

RUN apk add --no-cache python3 docker-cli docker-cli-compose curl
WORKDIR /app
COPY updater.py /app/updater.py
RUN mkdir -p /var/lib/querygate-updater/jobs

EXPOSE 9090
CMD ["python3", "/app/updater.py"]
