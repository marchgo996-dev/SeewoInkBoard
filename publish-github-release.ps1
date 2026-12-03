param(
    [Parameter(Mandatory = $true)]
    [string]$Token,
    [string]$Owner = "marchgo996-dev",
    [string]$Repo = "SeewoInkBoard",
    [string]$Tag = "v1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"

Write-Host "[1/3] Pushing main branch and tag $Tag to GitHub..."
$authUrl = "https://$($Owner):$($Token)@github.com/$Owner/$Repo.git"
git -C $root push $authUrl main --force
git -C $root push $authUrl $Tag --force

$headers = @{
    Authorization = "Bearer $Token"
    Accept        = "application/vnd.github+json"
    "User-Agent"  = "SeewoInkBoard-Release-Publisher"
}

Write-Host "[2/3] Creating or fetching GitHub Release $Tag..."
$release = $null
try {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Owner/$Repo/releases/tags/$Tag" -Headers $headers -Method Get
} catch {
    $body = @{
        tag_name   = $Tag
        name       = "SeewoInkBoard $Tag"
        body       = "SeewoInkBoard $Tag 正式发布！包含：绿色单文件 EXE、ZIP 解压版与自研 WPF 安装包（均免 .NET 运行库）。"
        draft      = $false
        prerelease = $false
    } | ConvertTo-Json -Depth 4
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Owner/$Repo/releases" -Headers $headers -Method Post -Body ([System.Text.Encoding]::UTF8.GetBytes($body)) -ContentType "application/json; charset=utf-8"
}

$releaseId = $release.id
if (-not $releaseId) { throw "Failed to get GitHub Release ID." }
$uploadBase = "https://uploads.github.com/repos/$Owner/$Repo/releases/$releaseId/assets"
$files = @(
    "SeewoInkBoard-$Tag-win-x64-SingleFile.exe",
    "SeewoInkBoard-$Tag-win-x64-Portable.zip",
    "SeewoInkBoard-$Tag-win-x64-Setup.exe"
)

Write-Host "[3/3] Uploading 3 release packages to release #$releaseId..."
foreach ($name in $files) {
    $path = Join-Path $dist $name
    if (-not (Test-Path $path)) { throw "Missing artifact: $path" }

    # Delete existing asset with same name if re-uploading
    $existing = $release.assets | Where-Object { $_.name -eq $name }
    if ($existing) {
        Invoke-RestMethod -Uri $existing.url -Headers $headers -Method Delete | Out-Null
    }

    Write-Host "  Uploading $name..."
    $contentType = if ($name.EndsWith(".zip")) { "application/zip" } else { "application/octet-stream" }
    & curl.exe --fail --show-error -sS -X POST `
        -H "Authorization: Bearer $Token" `
        -H "Accept: application/vnd.github+json" `
        -H "Content-Type: $contentType" `
        --data-binary "@$path" `
        "${uploadBase}?name=$name" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to upload $name (curl exit $LASTEXITCODE)" }
    Write-Host "  Uploaded $name OK!"
}

Write-Host "Done! Published to: https://github.com/$Owner/$Repo/releases/tag/$Tag"
