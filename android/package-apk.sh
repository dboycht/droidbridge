#!/opt/homebrew/bin/bash
set -euo pipefail

if [[ $# != 2 || $1 != /* || ! -f $1 || -z $2 ]]; then
    echo "Usage: bash android/package-apk.sh /absolute/path/to/keystore alias" >&2
    exit 2
fi
tools="${ANDROID_HOME:?Set ANDROID_HOME}/build-tools/36.0.0"
cd "$(dirname "$0")/.."
version=$(cat version.txt)
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || exit 2
IFS=. read -r major minor patch <<< "$version"
code=$((10#$major * 1000000 + 10#$minor * 1000 + 10#$patch))
name="DroidBridge-$version-android.apk"
dest="dist/android-$version"
if [[ -e $dest ]]; then
    echo "Move existing $dest before packaging again." >&2
    exit 1
fi

./android/gradlew -p android :app:testDebugUnitTest :app:assembleRelease
mkdir -p .tmp
stage=$(mktemp -d .tmp/apk.XXXXXXXX)
trap 'rm -f "$stage/$name" "$stage/$name.sha256"; rmdir "$stage"' EXIT
"$tools/apksigner" sign --ks "$1" --ks-key-alias "$2" --v4-signing-enabled false \
    --out "$stage/$name" android/app/build/outputs/apk/release/app-release-unsigned.apk
"$tools/apksigner" verify --print-certs "$stage/$name"
metadata=$("$tools/aapt" dump badging "$stage/$name")
expected="package: name='io.github.dboycht.droidbridge' versionCode='$code' versionName='$version'"
if [[ $metadata != "$expected"* || $metadata == *application-debuggable* ]]; then
    echo "Unexpected APK identity, version or debug flag." >&2
    exit 1
fi
(
    cd "$stage"
    shasum -a 256 "$name" > "$name.sha256"
    shasum -a 256 -c "$name.sha256"
)
mkdir -p dist
mv "$stage" "$dest"
trap - EXIT
echo "$dest/$name"
