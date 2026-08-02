# IppClient.psm1 - minimal IPP/1.1 client (RFC 8010/8011) for Windows PowerShell 5.1
# No external dependencies. Speaks raw IPP over HTTP(S) so we can talk to printers
# without installing a driver or a queue.

$script:IppTag = @{
    Unsupported         = 0x10
    Unknown             = 0x12
    NoValue             = 0x13
    Integer             = 0x21
    Boolean             = 0x22
    Enum                = 0x23
    OctetString         = 0x30
    DateTime            = 0x31
    Resolution          = 0x32
    RangeOfInteger      = 0x33
    BegCollection       = 0x34
    TextWithLanguage    = 0x35
    NameWithLanguage    = 0x36
    EndCollection       = 0x37
    TextWithoutLanguage = 0x41
    NameWithoutLanguage = 0x42
    Keyword             = 0x44
    Uri                 = 0x45
    UriScheme           = 0x46
    Charset             = 0x47
    NaturalLanguage     = 0x48
    MimeMediaType       = 0x49
    MemberAttrName      = 0x4A
}

$script:IppOp = @{
    PrintJob             = 0x0002
    ValidateJob          = 0x0004
    CreateJob            = 0x0005
    SendDocument         = 0x0006
    CancelJob            = 0x0008
    GetJobAttributes     = 0x0009
    GetJobs              = 0x000A
    GetPrinterAttributes = 0x000B
}

$script:IppStatus = @{
    0x0000 = 'successful-ok'
    0x0001 = 'successful-ok-ignored-or-substituted-attributes'
    0x0002 = 'successful-ok-conflicting-attributes'
    0x0400 = 'client-error-bad-request'
    0x0401 = 'client-error-forbidden'
    0x0402 = 'client-error-not-authenticated'
    0x0403 = 'client-error-not-authorized'
    0x0404 = 'client-error-not-possible'
    0x0405 = 'client-error-timeout'
    0x0406 = 'client-error-not-found'
    0x0407 = 'client-error-gone'
    0x0408 = 'client-error-request-entity-too-large'
    0x0409 = 'client-error-request-value-too-long'
    0x040A = 'client-error-document-format-not-supported'
    0x040B = 'client-error-attributes-or-values-not-supported'
    0x040C = 'client-error-uri-scheme-not-supported'
    0x040D = 'client-error-charset-not-supported'
    0x040E = 'client-error-conflicting-attributes'
    0x040F = 'client-error-compression-not-supported'
    0x0410 = 'client-error-compression-error'
    0x0411 = 'client-error-document-format-error'
    0x0412 = 'client-error-document-access-error'
    0x0500 = 'server-error-internal-error'
    0x0501 = 'server-error-operation-not-supported'
    0x0502 = 'server-error-service-unavailable'
    0x0503 = 'server-error-version-not-supported'
    0x0504 = 'server-error-device-error'
    0x0505 = 'server-error-temporary-error'
    0x0506 = 'server-error-not-accepting-jobs'
    0x0507 = 'server-error-busy'
    0x0508 = 'server-error-job-canceled'
    0x0509 = 'server-error-multiple-document-jobs-not-supported'
}

# Printer state (RFC 8011 5.4.11) and job state (5.3.7) enums
$script:IppPrinterState = @{ 3 = 'idle'; 4 = 'processing'; 5 = 'stopped' }
$script:IppJobState = @{
    3 = 'pending'; 4 = 'pending-held'; 5 = 'processing'; 6 = 'processing-stopped'
    7 = 'canceled'; 8 = 'aborted'; 9 = 'completed'
}

function Get-IppTagTable { return $script:IppTag }
function Get-IppOpTable  { return $script:IppOp }

# ---------------------------------------------------------------- byte helpers

function Write-IppBe16 {
    param([System.IO.Stream]$Stream, [int]$Value)
    $Stream.WriteByte([byte](($Value -shr 8) -band 0xFF))
    $Stream.WriteByte([byte]($Value -band 0xFF))
}

function Write-IppBe32 {
    param([System.IO.Stream]$Stream, [int]$Value)
    $Stream.WriteByte([byte](($Value -shr 24) -band 0xFF))
    $Stream.WriteByte([byte](($Value -shr 16) -band 0xFF))
    $Stream.WriteByte([byte](($Value -shr 8) -band 0xFF))
    $Stream.WriteByte([byte]($Value -band 0xFF))
}

function Read-IppBe16 {
    param([byte[]]$Bytes, [int]$Offset)
    return [int]([int]$Bytes[$Offset] * 256 + [int]$Bytes[$Offset + 1])
}

function Read-IppBe32 {
    param([byte[]]$Bytes, [int]$Offset)
    return [int64]([int64]$Bytes[$Offset] * 16777216 + [int64]$Bytes[$Offset + 1] * 65536 +
                   [int64]$Bytes[$Offset + 2] * 256 + [int64]$Bytes[$Offset + 3])
}

# ------------------------------------------------------------------- encoding

function Write-IppAttribute {
    <#
      Writes one attribute. A [array] $Value emits a 1setOf (subsequent values
      carry a zero-length name, per RFC 8010 3.1.4).
    #>
    param(
        [System.IO.Stream]$Stream,
        [byte]$Tag,
        [string]$Name,
        $Value
    )
    $values = @($Value)
    for ($i = 0; $i -lt $values.Count; $i++) {
        $Stream.WriteByte($Tag)
        if ($i -eq 0) {
            $nameBytes = [System.Text.Encoding]::UTF8.GetBytes($Name)
            Write-IppBe16 -Stream $Stream -Value $nameBytes.Length
            $Stream.Write($nameBytes, 0, $nameBytes.Length)
        }
        else {
            Write-IppBe16 -Stream $Stream -Value 0
        }

        if ($Tag -eq 0x21 -or $Tag -eq 0x23) {
            Write-IppBe16 -Stream $Stream -Value 4
            Write-IppBe32 -Stream $Stream -Value ([int]$values[$i])
        }
        elseif ($Tag -eq 0x22) {
            Write-IppBe16 -Stream $Stream -Value 1
            if ($values[$i]) { $Stream.WriteByte(1) } else { $Stream.WriteByte(0) }
        }
        else {
            $valueBytes = [System.Text.Encoding]::UTF8.GetBytes([string]$values[$i])
            Write-IppBe16 -Stream $Stream -Value $valueBytes.Length
            $Stream.Write($valueBytes, 0, $valueBytes.Length)
        }
    }
}

# ------------------------------------------------------------------- decoding

function ConvertFrom-IppValue {
    param([byte]$Tag, [byte[]]$Raw)

    switch ($Tag) {
        0x21 { return Read-IppBe32 -Bytes $Raw -Offset 0 }
        0x23 { return Read-IppBe32 -Bytes $Raw -Offset 0 }
        0x22 { if ($Raw[0] -ne 0) { return $true } else { return $false } }
        0x13 { return '(no-value)' }
        0x12 { return '(unknown)' }
        0x10 { return '(unsupported)' }
        0x32 {
            if ($Raw.Length -lt 9) { return '(bad-resolution)' }
            $x = Read-IppBe32 -Bytes $Raw -Offset 0
            $y = Read-IppBe32 -Bytes $Raw -Offset 4
            if ($Raw[8] -eq 3) { $unit = 'dpi' } else { $unit = 'dpcm' }
            return "${x}x${y}${unit}"
        }
        0x33 {
            if ($Raw.Length -lt 8) { return '(bad-range)' }
            $lo = Read-IppBe32 -Bytes $Raw -Offset 0
            $hi = Read-IppBe32 -Bytes $Raw -Offset 4
            return "$lo..$hi"
        }
        default { return [System.Text.Encoding]::UTF8.GetString($Raw) }
    }
}

function ConvertFrom-IppResponse {
    param([byte[]]$Bytes)

    if ($null -eq $Bytes -or $Bytes.Length -lt 8) {
        throw "IPP response too short: $(if ($null -eq $Bytes) { 0 } else { $Bytes.Length }) bytes"
    }

    $statusCode = Read-IppBe16 -Bytes $Bytes -Offset 2
    $statusText = $script:IppStatus[$statusCode]
    if (-not $statusText) { $statusText = ('0x{0:X4}' -f $statusCode) }

    $result = [ordered]@{
        Version    = "$($Bytes[0]).$($Bytes[1])"
        StatusCode = $statusCode
        StatusText = $statusText
        RequestId  = Read-IppBe32 -Bytes $Bytes -Offset 4
        Ok         = ($statusCode -lt 0x0100)
        Attributes = [ordered]@{}
    }

    $i = 8
    $lastName = $null
    $collectionDepth = 0

    while ($i -lt $Bytes.Length) {
        $tag = $Bytes[$i]; $i++

        if ($tag -eq 0x03) { break }        # end-of-attributes-tag
        if ($tag -le 0x05) { continue }     # group delimiter (operation/job/printer/unsupported)

        if ($i + 2 -gt $Bytes.Length) { break }
        $nameLen = Read-IppBe16 -Bytes $Bytes -Offset $i; $i += 2
        $name = ''
        if ($nameLen -gt 0) {
            if ($i + $nameLen -gt $Bytes.Length) { break }
            $name = [System.Text.Encoding]::UTF8.GetString($Bytes, $i, $nameLen)
            $i += $nameLen
        }

        if ($i + 2 -gt $Bytes.Length) { break }
        $valueLen = Read-IppBe16 -Bytes $Bytes -Offset $i; $i += 2
        if ($i + $valueLen -gt $Bytes.Length) { break }
        $raw = New-Object byte[] $valueLen
        if ($valueLen -gt 0) { [System.Array]::Copy($Bytes, $i, $raw, 0, $valueLen) }
        $i += $valueLen

        # Skip the innards of collections (media-col etc.) - we do not need them
        # and flattening them would pollute the attribute table.
        if ($tag -eq 0x34) { $collectionDepth++; continue }
        if ($tag -eq 0x37) { if ($collectionDepth -gt 0) { $collectionDepth-- }; continue }
        if ($collectionDepth -gt 0) { continue }

        if ($nameLen -eq 0) { $name = $lastName } else { $lastName = $name }
        if (-not $name) { continue }

        $value = ConvertFrom-IppValue -Tag $tag -Raw $raw
        if ($result.Attributes.Contains($name)) {
            $result.Attributes[$name] = @($result.Attributes[$name]) + @($value)
        }
        else {
            $result.Attributes[$name] = $value
        }
    }

    return [pscustomobject]$result
}

# ------------------------------------------------------------------ transport

function Set-IppCertificatePolicy {
    # Printer TLS certs are self-signed essentially without exception. This is a
    # lab/PoC accommodation - production must pin the cert or the device serial.
    if (-not ('IppCertPolicy' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Net;
using System.Security.Cryptography.X509Certificates;
public class IppCertPolicy : ICertificatePolicy {
    public bool CheckValidationResult(ServicePoint sp, X509Certificate cert, WebRequest req, int problem) {
        return true;
    }
}
'@
    }
    [System.Net.ServicePointManager]::CertificatePolicy = New-Object IppCertPolicy
    [System.Net.ServicePointManager]::SecurityProtocol =
        [System.Net.SecurityProtocolType]::Tls12 -bor [System.Net.SecurityProtocolType]::Tls11 -bor
        [System.Net.SecurityProtocolType]::Tls
}

function Invoke-IppOperation {
    <#
      .SYNOPSIS
        Sends one IPP operation and returns the parsed response.
      .PARAMETER Url
        HTTP(S) endpoint, e.g. http://10.10.21.50:631/ipp/print
      .PARAMETER PrinterUri
        Value for the printer-uri operation attribute, e.g. ipp://10.10.21.50:631/ipp/print
        Defaults to $Url with the scheme swapped to ipp/ipps.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][int]$Operation,
        [string]$PrinterUri,
        [hashtable[]]$OperationAttributes = @(),
        [hashtable[]]$JobAttributes = @(),
        [byte[]]$Document,
        [int]$TimeoutSec = 30,
        [int]$RequestId = 1
    )

    if (-not $PrinterUri) {
        $PrinterUri = $Url -replace '^https://', 'ipps://' -replace '^http://', 'ipp://'
    }
    if ($Url -like 'https://*') { Set-IppCertificatePolicy }

    $ms = New-Object System.IO.MemoryStream
    try {
        $ms.WriteByte(1); $ms.WriteByte(1)                       # IPP 1.1 - widest compatibility
        Write-IppBe16 -Stream $ms -Value $Operation
        Write-IppBe32 -Stream $ms -Value $RequestId

        $ms.WriteByte(0x01)                                      # operation-attributes-tag
        Write-IppAttribute -Stream $ms -Tag 0x47 -Name 'attributes-charset' -Value 'utf-8'
        Write-IppAttribute -Stream $ms -Tag 0x48 -Name 'attributes-natural-language' -Value 'en-us'
        Write-IppAttribute -Stream $ms -Tag 0x45 -Name 'printer-uri' -Value $PrinterUri
        foreach ($attr in $OperationAttributes) {
            Write-IppAttribute -Stream $ms -Tag $attr.Tag -Name $attr.Name -Value $attr.Value
        }

        if ($JobAttributes.Count -gt 0) {
            $ms.WriteByte(0x02)                                  # job-attributes-tag
            foreach ($attr in $JobAttributes) {
                Write-IppAttribute -Stream $ms -Tag $attr.Tag -Name $attr.Name -Value $attr.Value
            }
        }

        $ms.WriteByte(0x03)                                      # end-of-attributes-tag
        if ($Document -and $Document.Length -gt 0) {
            $ms.Write($Document, 0, $Document.Length)
        }
        $body = $ms.ToArray()
    }
    finally { $ms.Dispose() }

    $request = [System.Net.HttpWebRequest]::Create($Url)
    $request.Method = 'POST'
    $request.ContentType = 'application/ipp'
    $request.Accept = 'application/ipp'
    $request.UserAgent = 'PrintToAny/0.1'
    $request.Timeout = $TimeoutSec * 1000
    $request.ReadWriteTimeout = $TimeoutSec * 1000
    $request.KeepAlive = $false
    $request.AllowAutoRedirect = $false
    $request.ServicePoint.Expect100Continue = $false             # some printers choke on it
    $request.ContentLength = $body.Length

    $stream = $request.GetRequestStream()
    try { $stream.Write($body, 0, $body.Length) } finally { $stream.Close() }

    $response = $null
    try {
        $response = $request.GetResponse()
    }
    catch [System.Net.WebException] {
        # An IPP error still arrives as a 200 normally; a real HTTP error means
        # wrong path/port. Surface the body if there is one.
        if ($_.Exception.Response) { $response = $_.Exception.Response }
        else { throw }
    }

    $out = New-Object System.IO.MemoryStream
    try {
        $rs = $response.GetResponseStream()
        $buffer = New-Object byte[] 16384
        while ($true) {
            $read = $rs.Read($buffer, 0, $buffer.Length)
            if ($read -le 0) { break }
            $out.Write($buffer, 0, $read)
        }
        $raw = $out.ToArray()
    }
    finally {
        $out.Dispose()
        $response.Close()
    }

    $parsed = ConvertFrom-IppResponse -Bytes $raw
    return $parsed
}

# ------------------------------------------------------------------ operations

function Get-IppPrinterAttributes {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Url,
        [switch]$All,
        [int]$TimeoutSec = 10
    )

    $requested = @(
        'printer-name', 'printer-make-and-model', 'printer-info', 'printer-location',
        'printer-state', 'printer-state-reasons', 'printer-state-message',
        'document-format-supported', 'document-format-default',
        'sides-supported', 'print-color-mode-supported', 'color-supported',
        'printer-resolution-default', 'printer-resolution-supported',
        'finishings-supported', 'media-ready', 'media-default',
        'ipp-versions-supported', 'operations-supported', 'compression-supported',
        'printer-device-id', 'printer-uuid', 'printer-dns-sd-name',
        'printer-uri-supported', 'uri-security-supported', 'uri-authentication-supported',
        'queued-job-count', 'printer-up-time', 'marker-levels', 'marker-names',
        'pdl-override-supported', 'multiple-document-jobs-supported'
    )
    if ($All) { $requested = @('all') }

    return Invoke-IppOperation -Url $Url -Operation $script:IppOp.GetPrinterAttributes `
        -TimeoutSec $TimeoutSec -OperationAttributes @(
            @{ Tag = 0x44; Name = 'requested-attributes'; Value = $requested }
        )
}

function Send-IppPrintJob {
    <#
      .SYNOPSIS
        Print-Job (0x0002): submits document bytes in a single request.
      .NOTES
        Buffers the whole document in memory. Fine for a PoC; production should
        use Create-Job + Send-Document with a streamed body.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][byte[]]$Document,
        [Parameter(Mandatory)][string]$DocumentFormat,   # e.g. application/postscript
        [string]$JobName = 'PrintToAny job',
        [string]$UserName = $env:USERNAME,
        [int]$Copies = 1,
        [ValidateSet('one-sided', 'two-sided-long-edge', 'two-sided-short-edge')]
        [string]$Sides,
        [ValidateSet('monochrome', 'color', 'auto')]
        [string]$ColorMode,
        [string]$Media,
        [int]$TimeoutSec = 180
    )

    $opAttrs = @(
        @{ Tag = 0x42; Name = 'requesting-user-name'; Value = $UserName }
        @{ Tag = 0x42; Name = 'job-name'; Value = $JobName }
        @{ Tag = 0x49; Name = 'document-format'; Value = $DocumentFormat }
    )

    $jobAttrs = @()
    if ($Copies -gt 1) { $jobAttrs += @{ Tag = 0x21; Name = 'copies'; Value = $Copies } }
    if ($Sides)        { $jobAttrs += @{ Tag = 0x44; Name = 'sides'; Value = $Sides } }
    if ($ColorMode)    { $jobAttrs += @{ Tag = 0x44; Name = 'print-color-mode'; Value = $ColorMode } }
    if ($Media)        { $jobAttrs += @{ Tag = 0x44; Name = 'media'; Value = $Media } }

    return Invoke-IppOperation -Url $Url -Operation $script:IppOp.PrintJob `
        -OperationAttributes $opAttrs -JobAttributes $jobAttrs `
        -Document $Document -TimeoutSec $TimeoutSec
}

function Get-IppJobState {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Url,
        [Parameter(Mandatory)][int]$JobId,
        [int]$TimeoutSec = 15
    )

    $response = Invoke-IppOperation -Url $Url -Operation $script:IppOp.GetJobAttributes `
        -TimeoutSec $TimeoutSec -OperationAttributes @(
            @{ Tag = 0x21; Name = 'job-id'; Value = $JobId }
            @{ Tag = 0x44; Name = 'requested-attributes'; Value = @(
                'job-id', 'job-state', 'job-state-reasons', 'job-state-message',
                'job-impressions-completed', 'job-media-sheets-completed') }
        )

    $stateNum = $response.Attributes['job-state']
    $stateName = $script:IppJobState[[int]$stateNum]
    if (-not $stateName) { $stateName = "state-$stateNum" }

    return [pscustomobject][ordered]@{
        Ok           = $response.Ok
        StatusText   = $response.StatusText
        JobId        = $JobId
        State        = $stateName
        StateNumber  = $stateNum
        StateReasons = @($response.Attributes['job-state-reasons'])
        Impressions  = $response.Attributes['job-impressions-completed']
        Raw          = $response
    }
}

function Get-IppPrinterStateName {
    param($StateNumber)
    $name = $script:IppPrinterState[[int]$StateNumber]
    if ($name) { return $name }
    return "state-$StateNumber"
}

Export-ModuleMember -Function @(
    'Invoke-IppOperation', 'Get-IppPrinterAttributes', 'Send-IppPrintJob',
    'Get-IppJobState', 'ConvertFrom-IppResponse', 'Get-IppPrinterStateName',
    'Get-IppTagTable', 'Get-IppOpTable', 'Set-IppCertificatePolicy'
)
