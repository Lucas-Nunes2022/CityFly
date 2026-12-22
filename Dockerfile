FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY CityFly.csproj ./
RUN dotnet restore CityFly.csproj

COPY . ./
RUN dotnet publish CityFly.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /out ./
RUN mkdir -p /app/App_Data && chown -R $APP_UID:$APP_UID /app/App_Data

USER $APP_UID

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_GCHeapHardLimit=0x18000000

EXPOSE 8080
VOLUME ["/app/App_Data"]

ENTRYPOINT ["dotnet", "CityFly.dll"]
