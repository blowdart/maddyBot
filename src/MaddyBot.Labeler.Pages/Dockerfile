# check=skip=InvalidDefaultArgInFrom

# LABELER_IMAGE has no default: the release workflow must pass the verified upstream digest.
# Adds MaddyBot's operator Terms and Privacy pages to the verified stock labeler host.
# Build from the repository root, passing the verified upstream image by digest:
#   docker build --platform linux/amd64 --file src/MaddyBot.Labeler.Pages/Dockerfile \
#     --build-arg LABELER_IMAGE=ghcr.io/blowdart/idunno-bluesky-labeler-postgresql@sha256:<digest> .
ARG LABELER_IMAGE

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/MaddyBot.Labeler.Pages/ src/MaddyBot.Labeler.Pages/
RUN dotnet publish src/MaddyBot.Labeler.Pages/MaddyBot.Labeler.Pages.csproj --configuration Release --output /overlay \
    && install -d -m 0755 /layer/opt/maddybot \
    && install -m 0444 /overlay/MaddyBot.Labeler.Pages.dll /layer/opt/maddybot/MaddyBot.Labeler.Pages.dll

FROM ${LABELER_IMAGE}
# The add-on is root-owned and read-only; the stock host keeps running as its own non-root user.
COPY --from=build --chown=0:0 /layer/ /
# The startup hook makes the add-on loadable by name; the hosting startup then puts its pages first.
ENV DOTNET_STARTUP_HOOKS=/opt/maddybot/MaddyBot.Labeler.Pages.dll \
    ASPNETCORE_HOSTINGSTARTUPASSEMBLIES=MaddyBot.Labeler.Pages
