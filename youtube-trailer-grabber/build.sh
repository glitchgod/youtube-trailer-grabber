#!/usr/bin/env bash
# Builds the plugin and packages it for Jellyfin 12.1. Needs the .NET 10 SDK and internet access to nuget.org.
set -euo pipefail
cd "$(dirname "$0")"
VERSION="$(tr -d ' \r\n' < VERSION)"
CHANGELOG="$(head -n1 CHANGELOG.txt | tr -d '"\r')"
NAME="YouTube Trailer Grabber"
rm -rf out dist
dotnet publish Jellyfin.Plugin.YouTubeTrailerGrabber -c Release -o out -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION"
mkdir -p dist
cp out/Jellyfin.Plugin.YouTubeTrailerGrabber.dll dist/
cat > dist/meta.json <<JSON
{
  "category": "Metadata",
  "changelog": "$CHANGELOG",
  "description": "Finds each movie's trailer on YouTube and saves it where Jellyfin picks it up as a local trailer.",
  "guid": "ded89365-32bf-4db9-85d7-c7da4ba32857",
  "name": "$NAME",
  "overview": "Finds each movie's trailer on YouTube and saves it where Jellyfin picks it up as a local trailer.",
  "owner": "YouTube Trailer Grabber",
  "targetAbi": "12.1.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "$VERSION",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": ["Jellyfin.Plugin.YouTubeTrailerGrabber.dll"]
}
JSON
(cd dist && zip -q -r "../YouTubeTrailerGrabber_${VERSION}.zip" .)
ZIP="YouTubeTrailerGrabber_${VERSION}.zip"
echo
echo "Built $ZIP"
echo "Install:"
echo "  sudo mkdir -p \"/var/lib/jellyfin/plugins/${NAME}_${VERSION}\""
echo "  sudo cp dist/* \"/var/lib/jellyfin/plugins/${NAME}_${VERSION}/\""
echo "  sudo systemctl restart jellyfin"
