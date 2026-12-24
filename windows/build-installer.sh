#!/usr/bin/env bash
# Builds the installer from the current source. Usage: ./build-installer.sh <output folder>. Runs only on Windows.
set -euo pipefail
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
if [[ "${GITHUB_REF:-}" == refs/tags/* && "$GITHUB_REF_NAME" != "windows-v$version" ]]; then echo "The tag does not match version $version."; exit 1; fi
app=$(mktemp -d)
dotnet tool restore
dotnet publish src/Voice.App -c Release -f net10.0-windows10.0.19041.0 -o "$app"
dotnet vpk pack --runtime win-x64 --packId AInautenVoice --packVersion "$version" --packDir "$app" --mainExe AInautenVoice.exe \
  --packTitle "AInauten Voice" --packAuthors MediaPublishing --icon src/Voice.App/Assets/app.ico --noPortable --outputDir "$1"
ls -l "$1"
