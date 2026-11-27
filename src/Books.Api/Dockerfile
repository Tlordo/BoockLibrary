FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Shared/Shared.csproj src/Shared/
COPY src/Books.Api/Books.Api.csproj src/Books.Api/
RUN dotnet restore src/Books.Api/Books.Api.csproj
COPY src/Shared/ src/Shared/
COPY src/Books.Api/ src/Books.Api/
RUN dotnet publish src/Books.Api/Books.Api.csproj -c Release -o /out --no-restore
FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_HTTP_PORTS=8080
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Books.Api.dll"]
