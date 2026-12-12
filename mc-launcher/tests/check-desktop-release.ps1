$ErrorActionPreference = 'Stop'
$workflow = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../../.github/workflows/desktop-release.yml')

function Get-WorkflowStep([string]$name) {
    $pattern = '(?m)^      - name: ' + [regex]::Escape($name) + '\r?\n(?:(?!^      - ).*\r?\n)*?^        run: \|\r?\n(?<body>(?:^ {10}[^\r\n]*(?:\r?\n|$))+)'
    $step = [regex]::Match($workflow, $pattern)
    if (!$step.Success) { throw "Workflow step not found: $name" }
    [scriptblock]::Create(($step.Groups['body'].Value -replace '(?m)^ {10}', ''))
}

function Assert-Equal($expected, $actual, [string]$description) {
    if ($expected -cne $actual) { throw "$description expected '$expected', got '$actual'" }
}

# Shadow any installed executable. Neither step is allowed to use a real GitHub client.
$calls = [System.Collections.Generic.List[object]]::new()
function gh {
    $calls.Add([string[]]$args)
    $global:LASTEXITCODE = 0
}

$parse = Get-WorkflowStep '检查版本标签'
$publish = Get-WorkflowStep '上传完整草稿并发布'
$env:GITHUB_ENV = Join-Path ([IO.Path]::GetTempPath()) ("fangyu-release-" + [guid]::NewGuid().ToString('N'))
$assets = 'desktop-payload/Fangyu.exe|desktop-payload/update.json|desktop-payload/update.json.sig'

try {
    $env:DRAFT_ONLY = 'false'
    foreach ($case in @(
        @{ Version = '1.0.0-preview.27'; Prerelease = 'true'; Latest = 'false' }
        @{ Version = '1.0.0-preview.28'; Prerelease = 'true'; Latest = 'false' }
        @{ Version = '1.0.0-Beta.2'; Prerelease = 'true'; Latest = 'false' }
        @{ Version = '1.0.0-RC.1'; Prerelease = 'true'; Latest = 'false' }
        @{ Version = '1.0.0'; Prerelease = 'false'; Latest = 'true' }
    )) {
        $calls.Clear()
        $env:RELEASE_TAG = "desktop-v$($case.Version)"
        [IO.File]::WriteAllText($env:GITHUB_ENV, '')
        & $parse
        $values = ConvertFrom-StringData -StringData (Get-Content -Raw -LiteralPath $env:GITHUB_ENV)
        Assert-Equal $case.Version $values.RELEASE_VERSION 'Parsed version'
        Assert-Equal $case.Prerelease $values.RELEASE_PRERELEASE 'Parsed release type'
        $env:RELEASE_VERSION = $values.RELEASE_VERSION
        $env:RELEASE_PRERELEASE = $values.RELEASE_PRERELEASE
        & $publish
        Assert-Equal 2 $calls.Count 'GitHub CLI call count'
        $create = $calls[0]
        $publishArgs = $calls[1]
        $title = "方隅 $($case.Version)"
        $expectedCreate = @('release', 'create', $env:RELEASE_TAG, '--verify-tag', '--draft',
            "--prerelease=$($case.Prerelease)", '--title', $title, '--notes-file', 'desktop-payload/release-notes.md') -join '|'
        Assert-Equal "$expectedCreate|$assets" ($create -join '|') 'Create arguments'
        Assert-Equal "release|edit|$($env:RELEASE_TAG)|--draft=false|--latest=$($case.Latest)" ($publishArgs -join '|') 'Edit arguments'
        Write-Output "PASS $($env:RELEASE_TAG) -> $($values.RELEASE_VERSION)"
        Write-Output "  gh $($create -join ' ')"
        Write-Output "  gh $($publishArgs -join ' ')"
    }

    $calls.Clear()
    $env:DRAFT_ONLY = 'true'
    & $publish
    Assert-Equal 1 $calls.Count 'Draft stops after creation'
    Assert-Equal 'create' $calls[0][1] 'Draft creation'
    $env:DRAFT_ONLY = 'false'

    foreach ($tag in @('desktop-v1.0', 'desktop-v1.0.0-', 'desktop-v1.0.0-preview..28',
        'desktop-v01.0.0', 'desktop-v1.0.0-rc.01', 'desktop-v1.0.0+build', "desktop-v1.0.0`n")) {
        $calls.Clear()
        $env:RELEASE_TAG = $tag
        [IO.File]::WriteAllText($env:GITHUB_ENV, '')
        $rejected = $false
        try { & $parse } catch { $rejected = $_.Exception.Message -eq '无效的桌面版本标签' }
        Assert-Equal $true $rejected 'Invalid tag rejected'
        Assert-Equal '' ([IO.File]::ReadAllText($env:GITHUB_ENV)) 'No environment values for invalid tag'
        Assert-Equal 0 $calls.Count 'No GitHub CLI calls'
        Write-Output "PASS rejected tag: $($tag | ConvertTo-Json -Compress)"
    }

    $env:RELEASE_PRERELEASE = ''
    $rejected = $false
    try { & $publish } catch { $rejected = $_.Exception.Message -eq '缺少有效的桌面发布类型' }
    Assert-Equal $true $rejected 'Missing release classification rejected'
    Assert-Equal 0 $calls.Count 'No GitHub CLI calls without classification'
    Write-Output 'PASS missing classification blocked before GitHub CLI'
}
finally {
    Remove-Item -LiteralPath $env:GITHUB_ENV
}
