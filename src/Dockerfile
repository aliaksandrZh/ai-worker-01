# One multi-stage Dockerfile for the control plane.
# Build: docker compose build (the task recipes export the image pins from the settings
# file's Build group, deploy/config/settings.json — ticket #132; no defaults here).

# the image pins are global ARGs so both FROMs resolve them (the task recipes pass the
# settings file's Build group as build args — no defaults here, ticket #132)
ARG DOTNET_SDK_IMAGE
ARG DOTNET_ASPNET_IMAGE

FROM ${DOTNET_SDK_IMAGE} AS build
ARG SERVICE
WORKDIR /source
COPY global.json Directory.Build.props Directory.Packages.props PiAgent.slnx ./
COPY Platform/ ./Platform/
COPY Persistence/ ./Persistence/
COPY Events/ ./Events/
COPY Orchestration/ ./Orchestration/
COPY GithubSync/ ./GithubSync/
COPY Publisher/ ./Publisher/
COPY RunWorker/ ./RunWorker/
COPY Hosts/ ./Hosts/
RUN dotnet publish "Hosts/$SERVICE/PiAgent.$SERVICE.csproj" -c Release -o /app -p:UseAppHost=false

FROM ${DOTNET_ASPNET_IMAGE}
ARG SERVICE
# curl is used by compose healthchecks (/healthz).
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
ENV APP_ENTRY=PiAgent.$SERVICE.dll
ENTRYPOINT ["sh", "-c", "exec dotnet $APP_ENTRY"]
