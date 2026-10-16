FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app


FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["GB28181.Server/GB28181.Server.csproj", "GB28181.Server/"]
RUN dotnet restore "GB28181.Server/GB28181.Server.csproj"

COPY . .
WORKDIR "/src/GB28181.Server"
RUN dotnet build "GB28181.Server.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "GB28181.Server.csproj" -c Release -o /app/publish

FROM base AS final

EXPOSE 80
EXPOSE 443

WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "GB28181.Server.dll"]