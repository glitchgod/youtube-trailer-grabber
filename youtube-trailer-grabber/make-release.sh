#!/usr/bin/env bash
# CI helper: builds the plugin zip and manifest.json. Needs VERSION and REPO (owner/name) in the environment.
set -euo pipefail
cd "$(dirname "$0")"
NAME="YouTube Trailer Grabber"
CHANGELOG="$(head -n1 CHANGELOG.txt | tr -d '"\r')"
ZIP="YouTubeTrailerGrabber_${VERSION}.zip"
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
(cd dist && zip -q -r "../$ZIP" .)
SUM="$(md5sum "$ZIP" | cut -d' ' -f1)"
cat > manifest.json <<JSON
[
  {
    "guid": "ded89365-32bf-4db9-85d7-c7da4ba32857",
    "name": "$NAME",
    "description": "Finds each movie's trailer on YouTube and saves it where Jellyfin picks it up as a local trailer.",
    "overview": "Finds each movie's trailer on YouTube and saves it where Jellyfin picks it up as a local trailer.",
    "owner": "YouTube Trailer Grabber",
    "category": "Metadata",
    "versions": [
      {
        "version": "$VERSION",
        "changelog": "$CHANGELOG",
        "targetAbi": "12.1.0.0",
        "sourceUrl": "https://github.com/${REPO}/releases/download/v${VERSION}/${ZIP}",
        "checksum": "$SUM",
        "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
      }
    ]
  }
]
JSON
echo "Built $ZIP"
