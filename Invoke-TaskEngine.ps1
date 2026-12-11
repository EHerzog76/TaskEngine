param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Enqueue', 'StopTask', 'Status', 'GetAll')]
    [string]$Action,
    [string]$BaseUrl = 'http://localhost:8080',
    [string]$username = "admin",
    [string]$password = "SuperSecret123!",
    [string]$Runtime,
    [string]$Command,
    [string]$Arguments = "",
    [string]$JobId
)

if ($Action -eq 'Enqueue') {
    if ([string]::IsNullOrWhiteSpace($Command)) {
        throw 'Enqueue requires a -Command.'
    }
    if ($PSBoundParameters.ContainsKey('JobId')) {
        throw '-JobId can only be used with -Action Status.'
    }
} elseif (($Action -eq 'Status') -or ($Action -eq 'StopTask')) {
    if ([string]::IsNullOrWhiteSpace($JobId)) {
        throw 'Status and StopTask require -JobId.'
    }
} elseif ($PSBoundParameters.ContainsKey('Runtime') -or $PSBoundParameters.ContainsKey('Command')) {
    throw '-Runtime and -Command can only be used with -Action Enqueue.'
}

$TastStatus = @("Queued",
        "Running",
        "Completed",
        "Failed",
        "Stopped",
        "Unknown")

$baseAddress = $BaseUrl.TrimEnd('/')
$credentialText = '{0}:{1}' -f $username, $password
$credentialBytes = [Text.Encoding]::UTF8.GetBytes($credentialText)
$authorization = [Convert]::ToBase64String($credentialBytes)
$headers = @{
    Authorization = "Basic $authorization"
}

$result = $null
if ($Action -eq 'Enqueue') {
    $body = @{
        Runtime   = $Runtime
        Command   = $Command
        Arguments = $Arguments
    } | ConvertTo-Json

    Invoke-RestMethod `
        -Uri "$baseAddress/api/Tasks/enqueue" `
        -Method Post `
        -Headers $headers `
        -ContentType 'application/json' `
        -Body $body
} elseif ($Action -eq 'StopTask') {
    $encodedJobId = [Uri]::EscapeDataString($JobId)
    Invoke-RestMethod `
        -Uri "$baseAddress/api/Tasks/$encodedJobId/stop" `
        -Method Post `
        -Headers $headers
} elseif ($Action -eq 'GetAll') {
    $result = Invoke-RestMethod `
        -Uri "$baseAddress/api/Tasks" `
        -Method Get `
        -Headers $headers
    $result | ForEach-Object {
        $_.Status = $TastStatus[$_.Status]
    }
    $result
} else {
    $encodedJobId = [Uri]::EscapeDataString($JobId)
    $result = Invoke-RestMethod `
        -Uri "$baseAddress/api/Tasks/$encodedJobId" `
        -Method Get `
        -Headers $headers
    $result.Status = $TastStatus[$result.Status]
    $result
}
