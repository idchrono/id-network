#!/usr/bin/env bash
# Test for .githooks/pre-commit (spec #423): the hook must refuse a commit whose formatter-scope file is partially
# staged, re-stage only the fully staged .cs files after dotnet format, and skip the formatter for non-code commits.
#
#   bash scripts/tests/pre-commit.test.sh
#
# Every case git-inits a throwaway repo (identity from GIT_AUTHOR_*/GIT_COMMITTER_* env vars, no global config is
# touched), copies .githooks/pre-commit into it, commits a baseline (src/A.cs, README.md, .editorconfig, a stub
# IdNet.slnx) and runs `bash .githooks/pre-commit` from the repo root, as git runs it, with a fake `dotnet` prepended
# to PATH: it logs every argv to $FAKE_LOG, answers `workload list` with an android line (so the hook takes the
# solution style path) and `format` appends a marker line to each file named in $FAKE_FORMAT. Partial staging is
# built deterministically with `git apply --cached` of a one-hunk patch — never interactive `git add -p`.
# Prints PASS/FAIL per check; exits non-zero when any check fails. CI runs it (with every other harness) through
# scripts/tests/run-all.sh.

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
HOOK="$REPO_ROOT/.githooks/pre-commit"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

FAILS=0
CASE=0
D=""                          # current sandbox dir
RC=0
OUT=""
ERR=""
LOG=""
FAKE_FORMAT=""                # space-separated repo-root-relative files the fake `format` rewrites

# check NAME 'COMMAND' — PASS when COMMAND (evaluated as one shell command string) succeeds.
check() {
  local name="$1"
  if eval "$2"; then echo "PASS  $name"; else echo "FAIL  $name"; FAILS=$((FAILS + 1)); dump; fi
}

dump() {
  echo "      rc=$RC"
  echo "      --- stdout";     sed 's/^/      | /' "$OUT"
  echo "      --- stderr";     sed 's/^/      | /' "$ERR"
  echo "      --- dotnet log"; sed 's/^/      | /' "$LOG"
}

# make_sandbox — a fresh repo with the hook, the fake dotnet and the baseline commit; resets D/OUT/ERR/LOG.
make_sandbox() {
  CASE=$((CASE + 1))
  D="$WORK/case$CASE"
  mkdir -p "$D/bin" "$D/repo/src" "$D/repo/.githooks"
  cp "$HOOK" "$D/repo/.githooks/pre-commit"

  cat > "$D/bin/dotnet" <<'STUB'
#!/bin/sh
# Fake dotnet: logs every argv to $FAKE_LOG. `workload list` names the android workload, so the hook takes the
# solution style path. `format` appends a marker line to each file named in $FAKE_FORMAT (relative to the repo
# root — the hook runs it from there) and otherwise does nothing.
echo "dotnet $*" >> "${FAKE_LOG:?FAKE_LOG not set}"
if [ "$1" = "workload" ] && [ "$2" = "list" ]; then
  echo "android                    36.1.2/10.0.100        SDK 10.0.100"
  exit 0
fi
if [ "$1" = "format" ]; then
  for f in $FAKE_FORMAT; do
    [ -n "$f" ] || continue
    if [ -f "$f" ]; then
      printf '// formatted-by-fake\n' >> "$f"
    fi
  done
  exit 0
fi
exit 0
STUB
  chmod +x "$D/bin/dotnet"

  # Baseline files. In src/A.cs and README.md the two edit points are >= 8 unchanged lines apart, so `git diff`
  # splits their edits into two hunks (stage_one_hunk relies on that); .editorconfig likewise.
  cat > "$D/repo/src/A.cs" <<'EOF'
namespace IdNet;

public class A
{
    public int Value { get; set; }

    public void Run()
    {
        System.Console.WriteLine("start");
        System.Console.WriteLine("middle");
        System.Console.WriteLine("middle2");
        System.Console.WriteLine("middle3");
        System.Console.WriteLine("middle4");
        System.Console.WriteLine("middle5");
        System.Console.WriteLine("middle6");
        System.Console.WriteLine("middle7");
        System.Console.WriteLine("middle8");
        System.Console.WriteLine("end");
    }
}
EOF
  cat > "$D/repo/README.md" <<'EOF'
# Sandbox

Baseline readme.

Some text here.

Another line.

More text.

Even more.

Final line.
EOF
  cat > "$D/repo/.editorconfig" <<'EOF'
root = true

[*]
indent_style = space
indent_size = 4
max_line_length = 100

[*.cs]
csharp_space_after_cast = false

[*.js]
indent_size = 2

[*.{cs,csproj,slnx}]
tab_width = 4
EOF
  printf '<Solution>\n</Solution>\n' > "$D/repo/IdNet.slnx"

  git -C "$D/repo" init -q
  git -C "$D/repo" add -A
  GIT_AUTHOR_NAME=Sandbox GIT_AUTHOR_EMAIL=sandbox@example.invalid \
  GIT_COMMITTER_NAME=Sandbox GIT_COMMITTER_EMAIL=sandbox@example.invalid \
    git -C "$D/repo" commit -qm baseline

  OUT="$D/out"
  ERR="$D/err"
  LOG="$D/log"
  : > "$LOG"
  FAKE_FORMAT=""
}

# stage_one_hunk FILE NEW-CONTENT — leaves FILE partially staged: the index gets the first edit (the first hunk of
# the diff between HEAD and the new content, applied with `git apply --cached`), the working tree keeps both edits.
# Deterministic — no interactive `git add -p`; the sandbox files keep the two edits far enough apart that git
# splits them into exactly two hunks, and the split is asserted before the patch is applied.
stage_one_hunk() {
  local f="$1" content="$2"
  printf '%s\n' "$content" > "$D/repo/$f"
  git -C "$D/repo" diff -- "$f" > "$D/full.patch"
  if [ "$(grep -c '^@@' "$D/full.patch")" -ne 2 ]; then
    echo "FATAL: $f: expected the two edits to split into 2 hunks, got:" >&2
    sed 's/^/      | /' "$D/full.patch" >&2
    exit 2
  fi
  awk '/^@@/ { n++; if (n > 1) exit } { print }' "$D/full.patch" > "$D/staged.patch"
  if ! git -C "$D/repo" apply --cached "$D/staged.patch"; then
    echo "FATAL: git apply --cached failed for $f" >&2
    exit 2
  fi
}

# run_hook — run the hook from the repo root, as git runs it; sets RC/OUT/ERR (the fake dotnet logs to $LOG).
run_hook() {
  ( cd "$D/repo" && PATH="$D/bin:$PATH" FAKE_LOG="$LOG" FAKE_FORMAT="$FAKE_FORMAT" \
      bash .githooks/pre-commit ) > "$OUT" 2> "$ERR"
  RC=$?
}

# ---- (a) Partial .cs is refused -----------------------------------------------------------------
make_sandbox
stage_one_hunk src/A.cs 'namespace IdNet;

public class A
{
    public int Value { get; set; }

    public void Run()
    {
        System.Console.WriteLine("STAGED-EDIT");
        System.Console.WriteLine("middle");
        System.Console.WriteLine("middle2");
        System.Console.WriteLine("middle3");
        System.Console.WriteLine("middle4");
        System.Console.WriteLine("middle5");
        System.Console.WriteLine("middle6");
        System.Console.WriteLine("middle7");
        System.Console.WriteLine("middle8");
        System.Console.WriteLine("UNSTAGED-EDIT");
    }
}'
git -C "$D/repo" diff --cached > "$D/before.patch"
run_hook
check "a: partial .cs -> exit 1" "test '$RC' -eq 1"
check "a: stderr names src/A.cs" "grep -q 'src/A\.cs' '$ERR'"
check "a: stderr gives the stage-the-whole-file way" "grep -q 'git add --' '$ERR'"
check "a: stderr gives the move-aside way" "grep -q 'unstaged\.patch' '$ERR'"
check "a: stderr never suggests git stash" "! grep -qi stash '$ERR'"
check "a: the formatter was never invoked" "test ! -s '$LOG'"
check "a: the index is byte-identical to before" "cmp -s '$D/before.patch' <(git -C '$D/repo' diff --cached)"
check "a: the unstaged edit is still unstaged" "git -C '$D/repo' diff -- src/A.cs | grep -q 'UNSTAGED-EDIT'"

# ---- (b) A fully staged .cs is re-staged after formatting ----------------------------------------
make_sandbox
sed -i 's/WriteLine("start")/WriteLine("fully-staged-edit")/' "$D/repo/src/A.cs"
git -C "$D/repo" add -- src/A.cs
FAKE_FORMAT="src/A.cs"
run_hook
check "b: fully staged .cs -> exit 0" "test '$RC' -eq 0"
check "b: stdout ends with '1 reformatted file(s) re-staged'" "test \"\$(tail -n 1 '$OUT')\" = 'pre-commit: done (1 reformatted file(s) re-staged).'"
check "b: the index holds the formatter's rewrite" "git -C '$D/repo' show :src/A.cs | grep -q 'formatted-by-fake'"
check "b: nothing left unstaged in src/A.cs" "git -C '$D/repo' diff --quiet -- src/A.cs"

# ---- (c) Other partially staged files stay as staged ----------------------------------------------
make_sandbox
sed -i 's/WriteLine("start")/WriteLine("fully-staged-edit")/' "$D/repo/src/A.cs"
git -C "$D/repo" add -- src/A.cs
stage_one_hunk README.md '# Sandbox

Baseline readme (staged edit).

Some text here.

Another line.

More text.

Even more.

Final line (unstaged edit).
'
git -C "$D/repo" diff --cached -- README.md > "$D/readme-before.patch"
FAKE_FORMAT="src/A.cs"
run_hook
check "c: partial README + staged .cs -> exit 0" "test '$RC' -eq 0"
check "c: the staged README diff is unchanged" "cmp -s '$D/readme-before.patch' <(git -C '$D/repo' diff --cached -- README.md)"
check "c: the unstaged README line is not in the index" "! git -C '$D/repo' show :README.md | grep -q 'unstaged edit'"
check "c: the unstaged README line is still in the working tree" "grep -q 'unstaged edit' '$D/repo/README.md'"
check "c: the partial README is not reported as formatter-fixed" "! grep -q 'also fixed' '$OUT'"

# ---- (d) Nothing to re-stage ------------------------------------------------------------------------
make_sandbox
sed -i 's/WriteLine("start")/WriteLine("fully-staged-edit")/' "$D/repo/src/A.cs"
git -C "$D/repo" add -- src/A.cs
git -C "$D/repo" diff --cached > "$D/before.patch"
run_hook   # FAKE_FORMAT empty: the formatter changes nothing
check "d: formatter changed nothing -> exit 0" "test '$RC' -eq 0"
check "d: stdout ends with '0 reformatted file(s) re-staged'" "test \"\$(tail -n 1 '$OUT')\" = 'pre-commit: done (0 reformatted file(s) re-staged).'"
check "d: the index is unchanged" "cmp -s '$D/before.patch' <(git -C '$D/repo' diff --cached)"

# ---- (e) Partial build or style file is refused --------------------------------------------------------
make_sandbox
stage_one_hunk .editorconfig 'root = true

[*]
indent_style = space
indent_size = 2
max_line_length = 100

[*.cs]
csharp_space_after_cast = false

[*.js]
indent_size = 2

[*.{cs,csproj,slnx}]
tab_width = 2
'
run_hook
check "e: partial .editorconfig -> exit 1" "test '$RC' -eq 1"
check "e: stderr names .editorconfig" "grep -q '\.editorconfig' '$ERR'"
check "e: the formatter was never invoked" "test ! -s '$LOG'"

# ---- (f) JavaScript-only commit ----------------------------------------------------------------------------
make_sandbox
mkdir -p "$D/repo/packaging/openwrt/luci-app-idnet/htdocs/luci-static/resources/view/idnet"
printf 'L.view.extend({ render: function () { return uiDivElement(); } });\n' \
  > "$D/repo/packaging/openwrt/luci-app-idnet/htdocs/luci-static/resources/view/idnet/overview.js"
git -C "$D/repo" add -- packaging/openwrt/luci-app-idnet/htdocs/luci-static/resources/view/idnet/overview.js
run_hook
check "f: JS-only commit -> exit 0" "test '$RC' -eq 0"
check "f: the skip line is printed" "grep -q 'skipping dotnet format' '$OUT'"
check "f: the formatter was never invoked" "test ! -s '$LOG'"

# ---- (g) Partial .csproj is refused (the regex's .csproj alternative) --------------------------------------------
make_sandbox
cat > "$D/repo/src/IdNet.Tests.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="xunit.v3" Version="3.1.0" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.0" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="../IdNet.Client.Core/IdNet.Client.Core.csproj" />
  </ItemGroup>

</Project>
EOF
git -C "$D/repo" add -- src/IdNet.Tests.csproj
stage_one_hunk src/IdNet.Tests.csproj '<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>annotations</Nullable>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="xunit.v3" Version="3.1.0" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.0" />
  </ItemGroup>

  <ItemGroup>
    <ProjectReference Include="../IdNet.Shared/IdNet.Shared.csproj" />
  </ItemGroup>

</Project>'
run_hook
check "g: partial .csproj -> exit 1" "test '$RC' -eq 1"
check "g: stderr names src/IdNet.Tests.csproj" "grep -q 'IdNet\.Tests\.csproj' '$ERR'"
check "g: the formatter was never invoked" "test ! -s '$LOG'"

# ---- (h) Partial IdNet.slnx is refused (the regex's .slnx alternative) ---------------------------------------------
make_sandbox
cat > "$D/repo/IdNet.slnx" <<'EOF'
<Solution>
  <Project Path="src/IdNet.Core/IdNet.Core.csproj" />
  <Project Path="src/IdNet.Storage/IdNet.Storage.csproj" />
  <Project Path="src/IdNet.Server/IdNet.Server.csproj" />
  <Project Path="src/IdNet.Client.Core/IdNet.Client.Core.csproj" />
  <Project Path="src/IdNet.Client.Droid/IdNet.Client.Droid.csproj" />
  <Project Path="src/IdNet.Client.Linux/IdNet.Client.Linux.csproj" />
  <Project Path="src/IdNet.Client.Mac/IdNet.Client.Mac.csproj" />
  <Project Path="src/IdNet.Client.OpenWrt/IdNet.Client.OpenWrt.csproj" />
  <Project Path="tests/IdNet.Core.Tests/IdNet.Core.Tests.csproj" />
  <Project Path="tests/IdNet.Client.Droid.Tests/IdNet.Client.Droid.Tests.csproj" />
  <Project Path="tests/IdNet.Client.Linux.Tests/IdNet.Client.Linux.Tests.csproj" />
</Solution>
EOF
git -C "$D/repo" add -- IdNet.slnx
stage_one_hunk IdNet.slnx '<Solution>
  <Project Path="tests/IdNet.Storage.Tests/IdNet.Storage.Tests.csproj" />
  <Project Path="src/IdNet.Storage/IdNet.Storage.csproj" />
  <Project Path="src/IdNet.Server/IdNet.Server.csproj" />
  <Project Path="src/IdNet.Client.Core/IdNet.Client.Core.csproj" />
  <Project Path="src/IdNet.Client.Droid/IdNet.Client.Droid.csproj" />
  <Project Path="src/IdNet.Client.Linux/IdNet.Client.Linux.csproj" />
  <Project Path="src/IdNet.Client.Mac/IdNet.Client.Mac.csproj" />
  <Project Path="src/IdNet.Client.OpenWrt/IdNet.Client.OpenWrt.csproj" />
  <Project Path="tests/IdNet.Core.Tests/IdNet.Core.Tests.csproj" />
  <Project Path="tests/IdNet.Client.Droid.Tests/IdNet.Client.Droid.Tests.csproj" />
  <Project Path="tools/IdNet.ReleaseManifest/IdNet.ReleaseManifest.csproj" />
</Solution>'
run_hook
check "h: partial .slnx -> exit 1" "test '$RC' -eq 1"
check "h: stderr names IdNet.slnx" "grep -q 'IdNet\.slnx' '$ERR'"
check "h: the formatter was never invoked" "test ! -s '$LOG'"

# ---- (i) A file the formatter fixed but that was not staged is still reported --------------------------------------
make_sandbox
sed -i 's/WriteLine("start")/WriteLine("fully-staged-edit")/' "$D/repo/src/A.cs"
git -C "$D/repo" add -- src/A.cs
FAKE_FORMAT="src/A.cs README.md"   # README.md is clean before formatting: its difference is the formatter's
run_hook
check "i: formatter-fixed unstaged file -> exit 0" "test '$RC' -eq 0"
check "i: stdout reports the also-fixed file(s)" "grep -q 'also fixed file(s) not staged' '$OUT'"
check "i: the report names README.md" "grep -q '  README.md' '$OUT'"
check "i: the report does not name the re-staged src/A.cs" "! grep -q 'src/A\.cs' '$OUT'"

echo
if [ "$FAILS" -eq 0 ]; then echo "ALL PASS"; else echo "$FAILS check(s) FAILED"; exit 1; fi