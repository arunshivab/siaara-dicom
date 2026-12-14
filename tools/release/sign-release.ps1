<#
.SYNOPSIS
  Signs a SIAARA draft release on the owner's own computer and attaches the two signatures.

.DESCRIPTION
  The release key never leaves this computer (Arun, 18 Nov and 3 Dec 2026). For the draft release
  of the given tag this script, in this order:
    1. checks that the release is still a draft;
    2. reads .github/release-signers from main (as publish-package and verify-release do, R-252),
       checks its release@siaara line and the pinned fingerprint, and keeps only that one checked
       line for the verification in step 7 (R-257);
    3. downloads SHA256SUMS and EVERY file it lists, plus the attestation bundles, into a new
       folder, and checks every hash (R-247);
    4. checks the build provenance attestation of every archive, SBOM and the package
       (signer workflow release.yml, source ref the tag, self-hosted runners refused) (R-247);
    5. shows the tag, its commit and every hash, and asks you to type the tag to go on (R-247);
    6. signs Siaara.<label>.nupkg and SHA256SUMS (ssh-keygen asks for the passphrase, once per file);
    7. verifies both signatures against the checked signer line;
    8. checks again that the release is still a draft (R-253) and attaches
       Siaara.<label>.nupkg.sig and SHA256SUMS.sig (replacing older ones only if they are there);
    9. checks the draft one last time and publishes it (R-274, Arun 14 Dec 2026): still a draft;
       every asset other than the two signatures is the same asset (same id and name) as before
       step 3 and was uploaded by github-actions[bot]; the only .sig assets are the two just
       attached. Any difference stops the script and leaves the draft unpublished.
  Nothing is signed before steps 1 to 5 have passed. SHA256SUMS lists every archive, so its
  signature covers them.

  -NoPublish (default: off, i.e. the script publishes) stops after step 8 and leaves the draft for
  you to publish by hand. Publish it at once: verify-release re-checks it on publication.
  Needs only Windows PowerShell 5.1, the GitHub CLI (gh, signed in) and the OpenSSH client that
  comes with Windows.

  -NoAttestationOk (default: off; R-266, Arun 14 Dec 2026) is for a PRIVATE repository only, where
  GitHub makes no attestations without Enterprise Cloud. On a public repository any file without
  an attestation that verifies stops the script, with or without the switch. In a private
  repository the switch replaces the attestation by a substitute anchor that must hold in full:
  the release.yml run for the tag succeeded on the tag's commit; every asset of the draft except
  the .sig files was uploaded by github-actions[bot]; and the run's dist-* artifacts, downloaded
  here, hold every file SHA256SUMS lists with the same SHA-256. A file whose attached bundle does
  not verify always stops the script.

  -SelfTest runs the step 9 asset comparison on built-in example asset lists and exits (CI runs it,
  R-276).

  -CheckSignersFile <path> only reads and checks a release-signers file (step 2) and exits; the
  CI runs it on the committed .github/release-signers so the parsing cannot break unnoticed (R-258).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\release\sign-release.ps1 -Tag v0.1.0
#>
param(
    [string]$Tag,
    [string]$Repo = "arunshivab/siaara-dicom",
    [string]$Key = (Join-Path $HOME ".ssh\siaara-release"),
    [string]$WorkDir = (Join-Path $HOME "siaara-release-sign"),
    [switch]$NoAttestationOk,
    [switch]$NoPublish,
    [string]$CheckSignersFile,
    [switch]$SelfTest
)
$ErrorActionPreference = "Stop"
$Fingerprint = "SHA256:HzPifyVAJG0OGEi+Uw1ceVb7C44jrOoIWMIHlzc8Z5M"   # as in publish-package.yml

function Fail([string]$Message) { Write-Host "ERROR: $Message" -ForegroundColor Red; exit 1 }
function Run([string]$What) {
    # cmd /c keeps redirections byte-exact (Windows PowerShell 5.1 re-encodes its own pipes).
    cmd /c $What
    if ($LASTEXITCODE -ne 0) { Fail "this step failed: $What" }
}
function WriteAscii([string]$Path, [string]$Text) {
    [System.IO.File]::WriteAllText($Path, $Text, (New-Object System.Text.UTF8Encoding $false))
}

# Reads a release-signers file and returns its one checked line:
#   release@siaara namespaces="siaara-release" <key type> <key> [comment]   (as check_signers.sh reads it)
# The key must have the pinned fingerprint. $TempDir receives signer.pub for ssh-keygen -lf.
function Read-Signers([string]$Path, [string]$TempDir) {
    # Exactly one signer line, comments and blank lines aside, as check_signers.sh requires.
    $lines = @(Get-Content -LiteralPath $Path | Where-Object { $_ -notmatch '^\s*(#|$)' })
    if ($lines.Count -ne 1) { Fail "$Path must hold exactly one signer line (it has $($lines.Count))" }
    $parts = $lines[0].Trim() -split '\s+'
    if ($parts.Count -lt 4 -or $parts[0] -ne 'release@siaara' -or $parts[1] -ne 'namespaces="siaara-release"') {
        Fail "$Path is not 'release@siaara namespaces=""siaara-release"" <type> <key>'"
    }
    $pub = Join-Path $TempDir "signer.pub"
    WriteAscii $pub ($parts[2] + " " + $parts[3] + "`n")
    $fp = (ssh-keygen -lf $pub) -split '\s+'
    if ($LASTEXITCODE -ne 0) { Fail "ssh-keygen cannot read the key in $Path" }
    if ($fp[1] -ne $Fingerprint) { Fail "$Path holds key $($fp[1]), not the pinned $Fingerprint" }
    return ("release@siaara namespaces=""siaara-release"" " + $parts[2] + " " + $parts[3])
}

# Step 9's comparison (R-274, R-276). Returns $null when the draft may be published, else the reason.
# $Before: the non-.sig assets at step 1; $Now: all assets now; $LabelName: the version label.
function Test-DraftUnchanged($Before, $Now, [string]$LabelName) {
    $Before = @($Before); $Now = @($Now)
    $nowFiles = @($Now | Where-Object { -not $_.name.EndsWith(".sig") })
    $nowSigs = @($Now | Where-Object { $_.name.EndsWith(".sig") } | ForEach-Object { $_.name } | Sort-Object)
    $wantSigs = @("SHA256SUMS.sig", "Siaara.$LabelName.nupkg.sig" | Sort-Object)
    if (($nowSigs -join "|") -cne ($wantSigs -join "|")) { return "the draft's .sig assets are not exactly the two just attached: $($nowSigs -join ', ')" }
    if ($Before.Count -eq 0 -or $nowFiles.Count -ne $Before.Count) { return "the draft had $($Before.Count) assets at step 1 and has $($nowFiles.Count) now (signatures not counted)" }
    $assetId = { "{0}|{1}" -f $_.id, $_.name }
    $a = @($Before | ForEach-Object $assetId | Sort-Object)
    $b = @($nowFiles | ForEach-Object $assetId | Sort-Object)
    if ($a.Count -ne $Before.Count -or $b.Count -ne $nowFiles.Count -or ($a -join "`n") -cne ($b -join "`n")) { return "the draft's assets changed after step 1 (added, removed or replaced)" }
    foreach ($x in $nowFiles) {
        if ($x.uploader.login -ne "github-actions[bot]") { return "asset $($x.name) was uploaded by $($x.uploader.login), not by GitHub Actions" }
    }
    return $null
}

if ($SelfTest) {
    function A([long]$Id, [string]$Name, [string]$By = "github-actions[bot]") { [pscustomobject]@{ id = $Id; name = $Name; uploader = [pscustomobject]@{ login = $By } } }
    $b0 = @((A 1 "SHA256SUMS"), (A 2 "Siaara.0.1.0.nupkg"), (A 3 "siaara-0.1.0-linux-x64.tar.gz"))
    $sigs = @((A 10 "SHA256SUMS.sig" "arunshivab"), (A 11 "Siaara.0.1.0.nupkg.sig" "arunshivab"))
    $cases = @(
        @{ Name = "unchanged"; Now = $b0 + $sigs; Ok = $true },
        @{ Name = "replaced (new id)"; Now = @((A 1 "SHA256SUMS"), (A 2 "Siaara.0.1.0.nupkg"), (A 9 "siaara-0.1.0-linux-x64.tar.gz")) + $sigs; Ok = $false },
        @{ Name = "added"; Now = $b0 + @((A 4 "extra.zip")) + $sigs; Ok = $false },
        @{ Name = "removed"; Now = @((A 1 "SHA256SUMS"), (A 2 "Siaara.0.1.0.nupkg")) + $sigs; Ok = $false },
        @{ Name = "renamed"; Now = @((A 1 "SHA256SUMS"), (A 2 "Siaara.0.1.0.nupkg"), (A 3 "other.tar.gz")) + $sigs; Ok = $false },
        @{ Name = "not uploaded by Actions"; Now = @((A 1 "SHA256SUMS"), (A 2 "Siaara.0.1.0.nupkg"), (A 3 "siaara-0.1.0-linux-x64.tar.gz" "someone")) + $sigs; Ok = $false },
        @{ Name = "a third .sig"; Now = $b0 + $sigs + @((A 12 "x.sig")); Ok = $false },
        @{ Name = "one .sig missing"; Now = $b0 + @($sigs[0]); Ok = $false }
    )
    $failed = 0
    foreach ($c in $cases) {
        $why = Test-DraftUnchanged $b0 $c.Now "0.1.0"
        $pass = ($null -eq $why) -eq $c.Ok
        if (-not $pass) { $failed++ }
        Write-Host ("{0}  {1}: {2}" -f ($(if ($pass) { "ok  " } else { "FAIL" })), $c.Name, ($(if ($why) { $why } else { "publishable" })))
    }
    $why = Test-DraftUnchanged @() ($sigs) "0.1.0"
    if ($null -eq $why) { $failed++; Write-Host "FAIL  empty step-1 list was publishable" } else { Write-Host "ok    empty step-1 list: $why" }
    if ($failed) { Write-Host "SELF-TEST FAILED: $failed case(s)" -ForegroundColor Red; exit 1 }
    Write-Host "OK: step 9 self-test passed" -ForegroundColor Green
    exit 0
}

if (-not (Get-Command "ssh-keygen" -ErrorAction SilentlyContinue)) { Fail "ssh-keygen is not installed or not on PATH" }

if ($CheckSignersFile) {
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("siaara-signers-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $tmp | Out-Null
    try { $line = Read-Signers $CheckSignersFile $tmp } finally { Remove-Item -LiteralPath $tmp -Recurse -Force }
    Write-Host "OK: $CheckSignersFile has one release@siaara line with the pinned key $Fingerprint"
    exit 0
}

if (-not $Tag) { Fail "give the release tag: -Tag vX.Y.Z (or -Tag vX.Y.Z-rc.N)" }
if ($Tag -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+(-rc\.[1-9][0-9]*)?$') { Fail "'$Tag' is not a release tag (vX.Y.Z or vX.Y.Z-rc.N)" }
$Label = $Tag.Substring(1)
if (-not (Get-Command "gh" -ErrorAction SilentlyContinue)) { Fail "gh is not installed or not on PATH" }
if (-not (Test-Path -LiteralPath $Key)) { Fail "the release key is not at $Key" }

function Test-Draft {
    $isDraft = (gh release view $Tag --repo $Repo --json isDraft --jq .isDraft)
    if ($LASTEXITCODE -ne 0) { Fail "there is no release $Tag in $Repo" }
    if ($isDraft -ne "true") { Fail "$Tag is already published: sign a draft only" }
}

# The draft's assets as one object each (a draft can't be read by its tag, so search the list).
function Get-DraftAssets {
    $json = (gh api "repos/$Repo/releases?per_page=100") -join "`n"
    if ($LASTEXITCODE -ne 0) { Fail "cannot read the releases of $Repo" }
    $r = @(($json | ConvertFrom-Json) | Where-Object { $_.tag_name -eq $Tag })
    if ($r.Count -ne 1) { Fail "cannot find exactly one release $Tag" }
    return @($r[0].assets)
}

Write-Host "1. Is $Tag still a draft?"
Test-Draft
# R-274: the assets as they are before anything is downloaded; step 9 requires the same ones.
$before = @(Get-DraftAssets | Where-Object { -not $_.name.EndsWith(".sig") })

$dir = Join-Path $WorkDir $Label
if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
New-Item -ItemType Directory -Path $dir | Out-Null
$pkg = Join-Path $dir "Siaara.$Label.nupkg"
$sums = Join-Path $dir "SHA256SUMS"
$signersMain = Join-Path $dir "release-signers.main"
$signers = Join-Path $dir "release-signer"

Write-Host "2. The signer key: .github/release-signers on main, pinned fingerprint"
Run "gh api `"repos/$Repo/contents/.github/release-signers?ref=main`" -H `"Accept: application/vnd.github.raw`" > `"$signersMain`""
$signerLine = Read-Signers $signersMain $dir
WriteAscii $signers ($signerLine + "`n")   # step 7 verifies against this one checked line only (R-257)

Write-Host "3. Downloading SHA256SUMS and every file it lists into $dir"
Run "gh release download $Tag --repo $Repo --dir `"$dir`" --pattern SHA256SUMS"
$entries = @()
foreach ($l in (Get-Content -LiteralPath $sums)) {
    if ($l -eq "") { continue }
    if ($l -notmatch '^([0-9a-fA-F]{64}) [ *]([A-Za-z0-9][A-Za-z0-9._+-]*)$' -or $Matches[2] -match '\.\.') {
        Fail "SHA256SUMS has a line that is not '<sha256>  <file name>': $l"
    }
    $entries += [pscustomobject]@{ Hash = $Matches[1].ToLower(); Name = $Matches[2] }
}
if ($entries.Count -eq 0) { Fail "SHA256SUMS lists no files" }
if (@($entries | Where-Object { $_.Name -eq "Siaara.$Label.nupkg" }).Count -ne 1) { Fail "SHA256SUMS does not list Siaara.$Label.nupkg exactly once" }
if (@($entries.Name | Sort-Object -Unique).Count -ne $entries.Count) { Fail "SHA256SUMS lists a file twice" }

# The attestation bundle of each file: siaara-<label>-<platform>.sigstore.json covers the archive
# and its SBOM; Siaara.<label>.nupkg.sigstore.json covers the package (release.yml).
function Bundle-Name([string]$Name) {
    if ($Name -like "*.nupkg") { return "$Name.sigstore.json" }
    foreach ($ext in ".tar.gz", ".zip", ".spdx.json") {
        if ($Name.EndsWith($ext)) { return $Name.Substring(0, $Name.Length - $ext.Length) + ".sigstore.json" }
    }
    return $null
}
$assets = @(gh release view $Tag --repo $Repo --json assets --jq ".assets[].name")
if ($LASTEXITCODE -ne 0) { Fail "cannot list the assets of $Tag" }
$bundles = @($entries | ForEach-Object { Bundle-Name $_.Name } | Where-Object { $_ -and ($assets -contains $_) } | Sort-Object -Unique)
$patterns = (@($entries.Name) + $bundles | ForEach-Object { "--pattern `"$_`"" }) -join " "
Run "gh release download $Tag --repo $Repo --dir `"$dir`" $patterns"
foreach ($e in $entries) {
    $p = Join-Path $dir $e.Name
    if (-not (Test-Path -LiteralPath $p)) { Fail "$($e.Name) is listed in SHA256SUMS but is not attached to $Tag" }
    $have = (Get-FileHash -Algorithm SHA256 -LiteralPath $p).Hash.ToLower()
    if ($have -ne $e.Hash) { Fail "$($e.Name) does not match SHA256SUMS" }
}
Write-Host "   all $($entries.Count) files match SHA256SUMS"

Write-Host "4. Build provenance of every archive, SBOM and the package (release.yml at $Tag)"
$common = "--repo $Repo --signer-workflow $Repo/.github/workflows/release.yml --source-ref refs/tags/$Tag --deny-self-hosted-runners"
$unchecked = @()
foreach ($e in $entries) {
    $b = Bundle-Name $e.Name
    if (-not $b) { continue }
    $p = Join-Path $dir $e.Name
    if ($bundles -contains $b) {
        Run "gh attestation verify `"$p`" --bundle `"$(Join-Path $dir $b)`" $common > NUL"
        Write-Host "   $($e.Name): attestation verified (bundle $b)"
        continue
    }
    cmd /c "gh attestation verify `"$p`" $common > NUL 2>&1"
    if ($LASTEXITCODE -eq 0) { Write-Host "   $($e.Name): attestation verified (stored on GitHub)"; continue }
    $unchecked += $e.Name
}
$commit = (gh api "repos/$Repo/commits/$Tag" --jq .sha)
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$') { Fail "cannot read the commit of $Tag" }
$anchorRun = $null
if ($unchecked.Count -gt 0) {
    Write-Host "   No attestation could be checked for:" -ForegroundColor Yellow
    $unchecked | ForEach-Object { Write-Host "     $_" -ForegroundColor Yellow }
    # R-266 (Arun, 14 Dec 2026, option b): the waiver is only for a private repository, where no
    # attestation can exist without GitHub Enterprise Cloud. On a public repository a missing or
    # failing attestation always stops.
    $private = (gh api "repos/$Repo" --jq .private)
    if ($LASTEXITCODE -ne 0) { Fail "cannot read whether $Repo is private" }
    if ($private -ne "true") { Fail "$Repo is public, so these files must have an attestation that verifies: nothing is signed" }
    if (-not $NoAttestationOk) { Fail "files without a checked attestation in a private repository (run again with -NoAttestationOk to check the substitute anchor instead)" }
    Write-Host "   -NoAttestationOk: checking the substitute anchor instead (R-266)"
    # (1) The release.yml run that made the draft: a push of the tag, successful, on the tag's commit.
    # JSON is filtered here, not with --jq, so no quotes pass through Windows PowerShell 5.1's
    # native-argument quoting.
    $runsJson = (gh api "repos/$Repo/actions/workflows/release.yml/runs?event=push&branch=$Tag&per_page=50") -join "`n"
    if ($LASTEXITCODE -ne 0) { Fail "cannot list the release.yml runs of $Tag" }
    $run = @(($runsJson | ConvertFrom-Json).workflow_runs | Where-Object { $_.head_sha -eq $commit -and $_.conclusion -eq "success" }) | Select-Object -First 1
    if (-not $run) { Fail "no successful release.yml run for $Tag on ${commit}: nothing is signed" }
    $anchorRun = [string]$run.id
    Write-Host "   release.yml run $anchorRun built $Tag on $commit"
    # (2) Every asset of the draft other than signatures was uploaded by GitHub Actions.
    $relJson = (gh api "repos/$Repo/releases?per_page=50") -join "`n"
    if ($LASTEXITCODE -ne 0) { Fail "cannot read the releases of $Repo" }
    $rel = @(($relJson | ConvertFrom-Json) | Where-Object { $_.tag_name -eq $Tag }) | Select-Object -First 1
    if (-not $rel) { Fail "cannot find the draft release $Tag" }
    $assetsToCheck = @($rel.assets | Where-Object { -not $_.name.EndsWith(".sig") })
    if ($assetsToCheck.Count -eq 0) { Fail "the draft release $Tag has no assets" }
    foreach ($a in $assetsToCheck) {
        if ($a.uploader.login -ne "github-actions[bot]") { Fail "asset $($a.name) was uploaded by $($a.uploader.login), not by GitHub Actions" }
    }
    Write-Host "   all $($assetsToCheck.Count) assets were uploaded by github-actions[bot]"
    # (3) The files the run built match SHA256SUMS: its dist-* artifacts, downloaded and hashed.
    $runDir = Join-Path $dir "run-$anchorRun"
    Run "gh run download $anchorRun --repo $Repo --pattern dist-* --dir `"$runDir`""
    foreach ($e in $entries) {
        $found = @(Get-ChildItem -LiteralPath $runDir -Recurse -File | Where-Object { $_.Name -ceq $e.Name })
        if ($found.Count -eq 0) { Fail "$($e.Name) is not among the files release.yml run $anchorRun built" }
        foreach ($f in $found) {
            if ((Get-FileHash -Algorithm SHA256 -LiteralPath $f.FullName).Hash.ToLower() -ne $e.Hash) {
                Fail "$($e.Name) in release.yml run $anchorRun does not match SHA256SUMS"
            }
        }
    }
    Write-Host "   every file in SHA256SUMS matches what run $anchorRun built"
}

Write-Host "5. What you are about to sign"
Write-Host "   Release: $Repo $Tag (draft)"
Write-Host "   Commit:  $commit"
if ($anchorRun) { Write-Host "   Anchor:  release.yml run $anchorRun (no attestations: private repository, -NoAttestationOk)" }
Write-Host "   Signer:  release@siaara $Fingerprint"
foreach ($e in $entries) { Write-Host ("   {0}  {1}" -f $e.Hash, $e.Name) }
Write-Host ("   {0}  SHA256SUMS" -f (Get-FileHash -Algorithm SHA256 -LiteralPath $sums).Hash.ToLower())
$typed = Read-Host "Type the tag ($Tag) to sign these files, anything else stops"
if ($typed -cne $Tag) { Fail "not confirmed: nothing was signed" }

Write-Host "6. Signing (ssh-keygen asks for the key's passphrase for each file)"
foreach ($f in $pkg, $sums) {
    Remove-Item -LiteralPath "$f.sig" -ErrorAction SilentlyContinue
    ssh-keygen -Y sign -f $Key -n siaara-release $f
    if ($LASTEXITCODE -ne 0) { Fail "signing $f failed" }
}

Write-Host "7. Checking both signatures against the checked signer line"
foreach ($f in $pkg, $sums) {
    Run "ssh-keygen -Y verify -f `"$signers`" -I release@siaara -n siaara-release -s `"$f.sig`" < `"$f`""
}

Write-Host "8. Attaching the two signatures to the draft"
Test-Draft
$assets = @(gh release view $Tag --repo $Repo --json assets --jq ".assets[].name")
$clobber = ""
if (($assets -contains "Siaara.$Label.nupkg.sig") -or ($assets -contains "SHA256SUMS.sig")) { $clobber = " --clobber" }
Run "gh release upload $Tag `"$pkg.sig`" `"$sums.sig`" --repo $Repo$clobber"

Write-Host ""
Write-Host "Done: $Tag carries Siaara.$Label.nupkg.sig and SHA256SUMS.sig, both verified." -ForegroundColor Green
if ($NoPublish) {
    Write-Host "-NoPublish: publish the draft at https://github.com/$Repo/releases now (verify-release re-checks it)."
    exit 0
}

Write-Host "9. Last check of the draft, then publishing it"
Test-Draft
$why = Test-DraftUnchanged $before @(Get-DraftAssets) $Label
if ($why) { Fail "$why. Not published." }
Write-Host "   the same $($before.Count) assets as at step 1, all from GitHub Actions, plus the two signatures"
Run "gh release edit $Tag --repo $Repo --draft=false"
Write-Host "Published: https://github.com/$Repo/releases/tag/$Tag" -ForegroundColor Green
Write-Host "verify-release and publish-package now run on GitHub; check both are green."
