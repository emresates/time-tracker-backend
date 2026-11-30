FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/LifeTracker.Api/LifeTracker.Api.csproj src/LifeTracker.Api/
RUN dotnet restore src/LifeTracker.Api/LifeTracker.Api.csproj
COPY src/LifeTracker.Api/ src/LifeTracker.Api/
RUN dotnet publish src/LifeTracker.Api/LifeTracker.Api.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "LifeTracker.Api.dll"]
