[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [datetime]$StartDate,

    [Parameter(Mandatory = $true)]
    [datetime]$EndDate,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$EstateId,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$BaseUrl,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$SecurityServiceUrl,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$ClientId,

    [string]$ClientSecret
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($EndDate.Date -lt $StartDate.Date) {
    throw 'EndDate must be on or after StartDate.'
}

$dailyScript = Join-Path $PSScriptRoot 'Invoke-DailySettlementProcessing.ps1'
$parameters = @{
    EstateId           = $EstateId
    BaseUrl            = $BaseUrl
    SecurityServiceUrl = $SecurityServiceUrl
    ClientId           = $ClientId
}
if ($PSBoundParameters.ContainsKey('ClientSecret')) {
    $parameters.ClientSecret = $ClientSecret
}

for ($date = $StartDate.Date; $date -le $EndDate.Date; $date = $date.AddDays(1)) {
    $dateText = $date.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    if ($PSCmdlet.ShouldProcess($dateText, 'Process settlements')) {
        Write-Host "Processing settlements for $dateText"
        $parameters.SettlementDate = $date
        & $dailyScript @parameters
    }
    if ($date -eq $EndDate.Date) { break }
}
