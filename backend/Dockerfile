# AQUAWISE API image (ASP.NET Core, .NET 10 LTS)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Aquawise.Api/Aquawise.Api.csproj Aquawise.Api/
RUN dotnet restore Aquawise.Api/Aquawise.Api.csproj
COPY Aquawise.Api/ Aquawise.Api/
RUN dotnet publish Aquawise.Api/Aquawise.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
# Non-root user provided by the .NET base images
USER $APP_UID
ENTRYPOINT ["dotnet", "Aquawise.Api.dll"]
