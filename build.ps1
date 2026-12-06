# Builds everything, next to this script:
#   toggledark.exe              the app on its own
#   toggledark_forstore.msix    the package to submit to the Microsoft Store
#   toggledark_unsigned.msix    the package to install here, to try it out
# toggledark.csproj has more on each.

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Push-Location $PSScriptRoot
$destination = "$PSScriptRoot\toggledark.exe"
Get-Process toggledark -ErrorAction Ignore | Where-Object {$_.Path -eq $destination} | Stop-Process
dotnet publish -o .
dotnet publish -p:Msix=forstore
dotnet publish -p:Msix=unsigned
Pop-Location
