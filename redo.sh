#!/bin/sh
#
# Add every submodule of .gitmodules again, for a tree whose .git/modules was
# thrown away.

set -eu

cd "$(dirname "$0")"

git config -f .gitmodules --get-regexp '^submodule\..*\.path$' |
    while IFS=' ' read -r path_key path
    do
        url_key=$(printf '%s\n' "$path_key" | sed 's/\.path$/.url/')
        url=$(git config -f .gitmodules --get "$url_key")
        if [ -e "$path" ]; then
            echo "Skipping '$path': already exists" >&2
            continue
        fi
        git submodule add "$url" "$path"
    done
