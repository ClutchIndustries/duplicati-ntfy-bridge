FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY DuplicatiNtfyBridge.csproj ./
RUN dotnet restore DuplicatiNtfyBridge.csproj

COPY *.cs ./
RUN dotnet publish DuplicatiNtfyBridge.csproj --configuration Release --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DuplicatiNtfyBridge.dll"]
