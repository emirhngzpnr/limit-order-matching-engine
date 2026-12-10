$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$secretDirectory = Join-Path $repositoryRoot '.secrets'
$passwordPath = Join-Path $secretDirectory 'grafana_admin_password'

Push-Location $repositoryRoot
try {
    git check-ignore --quiet -- .secrets/grafana_admin_password
    if ($LASTEXITCODE -ne 0) {
        throw 'The local password path must be ignored by Git before initialization.'
    }

    if (-not (Test-Path -LiteralPath $passwordPath)) {
        New-Item -ItemType Directory -Force -Path $secretDirectory | Out-Null

        $randomBytes = New-Object byte[] 32
        $generator = [System.Security.Cryptography.RandomNumberGenerator]::Create()
        try {
            $generator.GetBytes($randomBytes)
        }
        finally {
            $generator.Dispose()
        }

        $password = [Convert]::ToBase64String($randomBytes)
        [System.IO.File]::WriteAllText(
            $passwordPath,
            $password,
            [System.Text.UTF8Encoding]::new($false))

        Write-Output 'Created a local Grafana password. Its contents were not printed.'
    }
    else {
        Write-Output 'Existing local Grafana password preserved.'
    }
}
finally {
    Pop-Location
}
