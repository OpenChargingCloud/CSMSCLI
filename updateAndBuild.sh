#!/bin/bash
#
# Pull this repository, sync its submodules and build the solution.
#
#   ./updateAndBuild.sh           # sync submodules to the commits pinned here
#   ./updateAndBuild.sh --tips    # advance every submodule to its remote default branch
#
# The ISO 15118 schemas are not in any of these repositories and are not
# fetched here either - that is a licence you accept yourself, once:
#
#   bash libs/WWCP_ISO15118/tools/download-schemas.sh
#
# Everything else the build needs it fetches itself: the frontend and the
# TypeScript/SASS compilers the libraries pin are installed by "npm ci" on the
# first build, and the OCPP stylesheets are compiled by the build rather than
# by hand.

set -euo pipefail

cd "$(dirname "$0")"

tips=0
for arg in "$@"; do
    case "$arg" in
        --tips)
            tips=1
            ;;
        -h|--help)
            echo "Usage: $0 [--tips]"
            echo "  (default)  pull this repo, sync submodules to their pinned commits, build"
            echo "  --tips     also advance every submodule to the tip of its remote default branch"
            exit 0
            ;;
        *)
            echo "Unknown argument: $arg" >&2
            echo "Usage: $0 [--tips]" >&2
            exit 2
            ;;
    esac
done

git pull --ff-only
git submodule update --init --recursive

if [ "$tips" -eq 1 ]; then
    git submodule update --remote
fi

#dotnet build CSMSCLI.slnx --configuration Release
dotnet build CSMSCLI.slnx
