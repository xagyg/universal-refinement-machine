# urm: run the Universal Refinement Machine from any folder.
#
#   urm [python|csharp] <command> [args...]
#
# python (the default) runs zspec2py, csharp runs zspec2cs. The language may also be
# written py, cs, c#, or with a leading - or -- (-python, --csharp). Everything after it
# is passed through unchanged, and file paths resolve from the folder you run it in.

$root = $PSScriptRoot
$rest = @($args)

function Show-Usage {
    Write-Output "usage: urm [python|csharp] <command> [args...]"
    Write-Output ""
    Write-Output "  python   run zspec2py (the default when no language is given)"
    Write-Output "  csharp   run zspec2cs"
    Write-Output ""
    Write-Output "examples:"
    Write-Output "  urm parse examples\guess_game.z"
    Write-Output "  urm csharp check examples\guess_game.z impl.cs"
    Write-Output ""
    Write-Output "urm python --help or urm csharp --help lists each tool's commands."
}

if ($rest.Count -eq 0 -or $rest[0] -in @('help', '-h', '--help', '/?')) {
    Show-Usage
    exit 0
}

$lang = 'python'
switch -Regex ($rest[0]) {
    '^-{0,2}(python|py)$'    { $lang = 'python'; $rest = @($rest | Select-Object -Skip 1) }
    '^-{0,2}(csharp|cs|c#)$' { $lang = 'csharp'; $rest = @($rest | Select-Object -Skip 1) }
}

if ($lang -eq 'python') {
    $py = Get-Command python -ErrorAction SilentlyContinue
    $pyArgs = @()
    if (-not $py) {
        $py = Get-Command py -ErrorAction SilentlyContinue
        $pyArgs = @('-3')
    }
    if (-not $py) {
        Write-Error "urm: Python was not found on PATH."
        exit 1
    }
    # Use the source in python\src directly, so no pip install is needed.
    $oldPath = $env:PYTHONPATH
    $src = Join-Path $root 'python\src'
    $env:PYTHONPATH = if ($oldPath) { "$src$([IO.Path]::PathSeparator)$oldPath" } else { $src }
    try {
        & $py.Source @pyArgs -m zspec2py @rest
        $code = $LASTEXITCODE
    } finally {
        $env:PYTHONPATH = $oldPath
    }
    exit $code
}
else {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Error "urm: dotnet was not found on PATH."
        exit 1
    }
    $project = Join-Path $root 'csharp\src\ZSpec2Cs'
    & dotnet run --project $project -- @rest
    exit $LASTEXITCODE
}
