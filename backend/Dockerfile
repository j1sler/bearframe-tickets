# Build from the repository root: docker compose does this. The result holds the web page and the server.
FROM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS web
WORKDIR /web
COPY package.json package-lock.json ./
# npm ignores it when a platform-specific package cannot be downloaded. Loading both compilers here fails the step instead,
# so that Docker does not keep a broken result.
RUN npm ci --ignore-scripts --no-audit --no-fund  && node -e "import('rolldown')" && node_modules/.bin/tsc --version
COPY tsconfig.json vite.config.mjs .env.api index.html mark.svg style.css *.ts *.tsx ./
COPY fonts ./fonts
COPY public ./public
RUN npm run build:api

FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
WORKDIR /src
# Only for the version.
COPY package.json /package.json
COPY backend/global.json backend/Directory.Build.props backend/Directory.Packages.props ./
COPY backend/src/TicketWeave.Server src/TicketWeave.Server
RUN dotnet restore src/TicketWeave.Server/TicketWeave.Server.csproj --locked-mode  && dotnet publish src/TicketWeave.Server/TicketWeave.Server.csproj --no-restore -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
# For the directory connector only: the LDAP library, and openssl to prepare the trusted CA.
RUN apt-get update && apt-get install -y --no-install-recommends libldap2 openssl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
COPY --from=web /web/dist-api wwwroot
COPY LICENSE backend/THIRD_PARTY_NOTICES.md ./
# A new named volume takes over this owner, so the server can keep its cookie keys without running as root.
RUN mkdir /keys && chown $APP_UID /keys
ENV DOTNET_EnableDiagnostics=0 ASPNETCORE_HTTP_PORTS=
USER $APP_UID
ENTRYPOINT ["dotnet", "TicketWeave.Server.dll"]
