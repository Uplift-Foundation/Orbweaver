#!/usr/bin/env bash
#
# Regenerate contracts/markdown-vectors.json (CB-351) from this checkout's own
# ChatMarkdown, and put the same bytes in both repos.
#
#   tools/regen-markdown-vectors.sh <Orbweaver-Mobile checkout>
#
# Run it in the same change as any edit to ChatMarkdown.cs, FileLink.cs or
# CloudSessionLink.cs that is meant to alter what a message looks like. The
# phones are tested against that file and so is this suite
# (MarkdownVectorContractTests), so a rule changed without a regeneration fails
# here, and a rule changed *with* one is a diff the mobile PR has to take.
#
# What it does, in order:
#
#   1. Refuses if the three shipped files the generator compiles are modified
#      in the working tree. The file is stamped with this checkout's short sha,
#      so vectors generated from uncommitted rules would name a commit that does
#      not contain them. Commit the rule change first, then regenerate.
#   2. Runs the mobile repo's generator (contracts/markdown-vectors-gen) with
#      OrbweaverRoot set to this checkout. The generator is built from a scratch
#      copy, so nothing is written into the mobile checkout's project folder and
#      no obj/ or bin/ appears there.
#   3. Writes the result to <mobile>/contracts/markdown-vectors.json and copies
#      it byte for byte to tests/UnitTests/Fixtures/markdown-vectors.json,
#      then compares the two with cmp.
#
# The mobile generator has to compile FileLink.cs (ChatMarkdown has called it
# since CB-363); until that lands on the mobile branch you are pointing at, the
# scratch copy of its csproj is patched to add it. A generator that already
# names FileLink.cs is left exactly as it is, so the script works against either.
#
# Landing order: the mobile checkout's contracts/ file is a working-tree
# change there. Commit it on the paired Orbweaver-Mobile branch; the two repos
# hold the same bytes only when both commits are made.

set -euo pipefail

if [ "$#" -ne 1 ]; then
  echo "usage: tools/regen-markdown-vectors.sh <Orbweaver-Mobile checkout>" >&2
  exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
mobile="$(cd "$1" && pwd)"
gen="$mobile/contracts/markdown-vectors-gen"
fixture="$root/tests/UnitTests/Fixtures/markdown-vectors.json"

[ -f "$gen/MarkdownVectors.csproj" ] || { echo "not an Orbweaver-Mobile checkout (no $gen/MarkdownVectors.csproj): $mobile" >&2; exit 2; }
[ -d "$mobile/contracts" ] || { echo "no contracts/ under $mobile" >&2; exit 2; }

# 1. The sha in the file has to be the sha of the rules in it.
dirty="$(git -C "$root" status --porcelain -- ChatMarkdown.cs FileLink.cs CloudSessionLink.cs)"
if [ -n "$dirty" ]; then
  echo "refusing: uncommitted changes to the files the generator compiles:" >&2
  echo "$dirty" >&2
  echo "commit them first, so the sha stamped into the vectors names them." >&2
  exit 1
fi
sha="$(git -C "$root" rev-parse --short=8 HEAD)"

# 2. A scratch copy of the generator, so the mobile checkout stays clean.
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
cp "$gen/Program.cs" "$gen/MarkdownVectors.csproj" "$scratch/"

if ! grep -q 'FileLink\.cs' "$scratch/MarkdownVectors.csproj"; then
  echo "note: the mobile generator does not compile FileLink.cs yet; adding it to the scratch copy only." >&2
  # Insert beside the CloudSessionLink line, the generator's existing second input.
  sed 's|^\( *\)<Compile Include="\$(OrbweaverRoot)/CloudSessionLink.cs"\(.*\)$|&\
\1<Compile Include="$(OrbweaverRoot)/FileLink.cs" Link="Desktop/FileLink.cs" />|' \
    "$scratch/MarkdownVectors.csproj" > "$scratch/patched.csproj"
  mv "$scratch/patched.csproj" "$scratch/MarkdownVectors.csproj"
  grep -q 'FileLink\.cs' "$scratch/MarkdownVectors.csproj" \
    || { echo "could not add FileLink.cs: the generator's csproj has no CloudSessionLink.cs line to anchor on" >&2; exit 1; }
fi

mkdir "$scratch/out"
dotnet run --project "$scratch/MarkdownVectors.csproj" -p:OrbweaverRoot="$root" -- "$scratch/out" "$sha"

# 3. Both repos, same bytes.
cp "$scratch/out/markdown-vectors.json" "$mobile/contracts/markdown-vectors.json"
mkdir -p "$(dirname "$fixture")"
cp "$scratch/out/markdown-vectors.json" "$fixture"
cmp "$mobile/contracts/markdown-vectors.json" "$fixture"

echo "wrote $mobile/contracts/markdown-vectors.json and $fixture (Orbweaver $sha)"
echo "next: commit the mobile file on the paired Orbweaver-Mobile branch, and this one here."
