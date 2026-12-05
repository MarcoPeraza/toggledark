$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Push-Location $PSScriptRoot
$destination = "$PSScriptRoot\toggledark.exe"
Get-Process toggledark -ErrorAction Ignore | Where-Object {$_.Path -eq $destination} | Stop-Process
dotnet publish toggledark.cs -o .
Pop-Location