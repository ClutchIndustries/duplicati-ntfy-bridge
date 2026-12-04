FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY DuplicatiNtfyBridge.csproj ./
RUN dotnet restore DuplicatiNtfyBridge.csproj

COPY *.cs ./
RUN dotnet publish DuplicatiNtfyBridge.csproj --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl vim \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /out ./
RUN install -d -m 0700 -o "$APP_UID" /var/lib/duplicati-ntfy-bridge /app/config

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DuplicatiNtfyBridge.dll"]
