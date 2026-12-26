FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY backend/Directory.Build.props ./
COPY backend/src/EpisodeAlert.Domain/EpisodeAlert.Domain.csproj src/EpisodeAlert.Domain/
COPY backend/src/EpisodeAlert.Application/EpisodeAlert.Application.csproj src/EpisodeAlert.Application/
COPY backend/src/EpisodeAlert.Infrastructure/EpisodeAlert.Infrastructure.csproj src/EpisodeAlert.Infrastructure/
COPY backend/src/EpisodeAlert.Worker/EpisodeAlert.Worker.csproj src/EpisodeAlert.Worker/
RUN dotnet restore src/EpisodeAlert.Worker/EpisodeAlert.Worker.csproj

COPY backend/src/ src/
RUN dotnet publish src/EpisodeAlert.Worker/EpisodeAlert.Worker.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "EpisodeAlert.Worker.dll"]
