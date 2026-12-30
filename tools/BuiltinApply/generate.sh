#!/usr/bin/env bash
# Run from the repository root with the Kubernetes v0.38.0 modules cached.
set -euo pipefail
tool=tools/BuiltinApply
work=$(mktemp -d)
trap 'chmod -R u+w "$work" && rm -rf "$work"' EXIT
modules="$(go env GOMODCACHE)/k8s.io"
if [[ -f ${1:-ref/controller-tools}/go.mod ]]; then
    cp "${1:-ref/controller-tools}"/go.{mod,sum} "$work/"
    chmod u+w "$work"/go.{mod,sum}
else
    cp "$modules/apiextensions-api@v0.38.0"/go.{mod,sum} "$work/"
    chmod u+w "$work"/go.{mod,sum}
fi
go -C "$work" mod edit -module=builtinapply -require=k8s.io/apiextensions-api@v0.38.0

for module in api apimachinery client-go apiextensions-api; do
    go -C "$work" mod edit -replace="k8s.io/$module=$modules/$module@v0.38.0"
done
go -C "$work" run -p 3 -mod=mod "$PWD/$tool/inspect.go" "$modules" > "$work/graph.json"
# In offline mode resolve packages from the NuGet global cache only.
restore=()
if [[ ${GOPROXY:-} == off ]]; then
    restore=(--source "$work")
fi
dotnet build "$tool" -m:3 -nr:false -warnaserror "${restore[@]}"
dotnet "$tool/bin/Debug/net11.0/BuiltinApply.dll" "$work/graph.json"
