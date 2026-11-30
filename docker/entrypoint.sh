#!/usr/bin/env sh
set -eu

export DOTNET_CLI_TELEMETRY_OPTOUT=true
export DOTNET_EnableDiagnostics=0
export DOTNET_NOLOGO=true

: "${ASF_PATH:=/app}"

cd "$ASF_PATH"

mkdir -p config logs

# In a container there is no usable STDIN, headless mode is what we want unless the user explicitly asked otherwise
: "${ASF_HEADLESS:=1}"
export ASF_HEADLESS

# Bind the IPC/WebUI endpoint to all interfaces, unless the user provided an explicit IPC.config (either through
# the bucket, or through ASF_IPC_CONFIG_JSON itself).
if [ -z "${ASF_IPC_CONFIG_JSON-}" ] && [ ! -f config/IPC.config ]; then
	ASF_IPC_CONFIG_JSON='{"Kestrel":{"Endpoints":{"Http":{"Url":"http://0.0.0.0:1242"}}}}'
	export ASF_IPC_CONFIG_JSON
fi

# ASF cannot restart itself inside a container (it would spawn a second process), restarts are up to the platform
set -- --no-restart "$@"

if [ -n "${ASF_ARGS-}" ]; then
	# shellcheck disable=SC2086 # intentional word splitting, ASF_ARGS is a list of arguments
	set -- $ASF_ARGS "$@"
fi

if [ ! -f "$ASF_PATH/ArchiSteamFarm.dll" ]; then
	echo "ERROR: $ASF_PATH/ArchiSteamFarm.dll could not be found!" >&2
	exit 1
fi

exec dotnet "$ASF_PATH/ArchiSteamFarm.dll" "$@"