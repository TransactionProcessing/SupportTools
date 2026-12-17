Describe 'Smallstep monitoring' {
    BeforeAll {
        . (Join-Path $PSScriptRoot '..\Invoke-DailySupportCheck.ps1')

        function New-TestCertificate {
            param([double] $Hours)
            $key = [System.Security.Cryptography.RSA]::Create(2048)
            try {
                $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
                    'CN=smallstep-test', $key, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
                    [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
                $certificate = $request.CreateSelfSigned([datetimeoffset]::UtcNow.AddDays(-2), [datetimeoffset]::UtcNow.AddHours($Hours))
                try { return [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.Export('Cert')) }
                finally { $certificate.Dispose() }
            }
            finally { $key.Dispose() }
        }
    }

    It 'accepts a healthy CA response and running service' {
        $context = [pscustomobject]@{
            Configuration = [pscustomobject]@{
                SmallstepCaHealth = @{ Enabled = $true; Url = 'https://ca.example/health'; TimeoutSeconds = 10 }
                SmallstepCaService = @{ Enabled = $true; ServiceName = 'StepCaDevelopment' }
            }
            SmallstepHealthProvider = { param($url, $timeout) @{ status = 'ok' } }
            SmallstepServiceProvider = { param($name) @{ Status = 'Running' } }
        }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Passed'
        (Test-SmallstepCaService $context).Status | Should -Be 'Passed'
    }

    It 'fails for unavailable, untrusted or unhealthy CA endpoints' {
        $context = [pscustomobject]@{
            Configuration = @{ SmallstepCaHealth = @{ Enabled = $true; Url = 'https://ca.example/health'; TimeoutSeconds = 10 } }
            SmallstepHealthProvider = { throw 'TLS trust failure' }
        }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Failed'
        $context.SmallstepHealthProvider = { throw 'Connection refused' }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Failed'
        $context.SmallstepHealthProvider = { @{ status = 'unhealthy' } }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Failed'
    }

    It 'reports stopped and inaccessible services' {
        $context = [pscustomobject]@{
            Configuration = @{ SmallstepCaService = @{ Enabled = $true; ServiceName = 'StepCaDevelopment' } }
            SmallstepServiceProvider = { @{ Status = 'Stopped' } }
        }
        (Test-SmallstepCaService $context).Status | Should -Be 'Failed'
        $context.SmallstepServiceProvider = { throw 'Access denied' }
        (Test-SmallstepCaService $context).Status | Should -Be 'Warning'
    }

    It 'classifies certificate expiry at <Hours> hours as <Expected>' -ForEach @(
        @{ Hours = -1; Expected = 'Failed' }
        @{ Hours = 3; Expected = 'Failed' }
        @{ Hours = 8; Expected = 'Warning' }
        @{ Hours = 20; Expected = 'Passed' }
    ) {
        $testCertificate = New-TestCertificate -Hours $Hours
        $provider = { param($uri, $timeout) $testCertificate }.GetNewClosure()
        $context = [pscustomobject]@{
            Configuration = @{ SmallstepCertificateExpiry = @{ Enabled = $true; WarningHours = 12; CriticalHours = 4; TimeoutSeconds = 10; Endpoints = @('https://service.example/health') } }
            SmallstepCertificateProvider = $provider
        }
        $result = Test-SmallstepCertificateExpiry $context
        $result.Status | Should -Be $Expected
        $result.Details[0].Subject | Should -Match 'smallstep-test'
        $result.Details[0].ExpiresAtUtc | Should -Not -BeNullOrEmpty
    }

    It 'reads public PEM files and reports unreadable files or TLS errors' {
        $certificate = New-TestCertificate -Hours 20
        try { $pem = [System.Security.Cryptography.PemEncoding]::WriteString('CERTIFICATE', $certificate.RawData) }
        finally { $certificate.Dispose() }
        $path = Join-Path $TestDrive 'server.crt'
        [IO.File]::WriteAllText($path, $pem)
        $context = [pscustomobject]@{
            ConfigPath = (Join-Path $TestDrive 'config.json')
            Configuration = @{ SmallstepCertificateExpiry = @{ Enabled = $true; WarningHours = 12; CriticalHours = 4; TimeoutSeconds = 10; CertificatePaths = @('server.crt'); Endpoints = @() } }
            SmallstepCertificateProvider = { throw 'TLS failure' }
        }
        (Test-SmallstepCertificateExpiry $context).Status | Should -Be 'Passed'
        $context.Configuration.SmallstepCertificateExpiry.Endpoints = @('https://service.example/health')
        (Test-SmallstepCertificateExpiry $context).Status | Should -Be 'Failed'
        $context.Configuration.SmallstepCertificateExpiry.CertificatePaths = @('missing.crt')
        (Test-SmallstepCertificateExpiry $context).Status | Should -Be 'Failed'
    }

    It 'reports renewal failures and clears them after a successful renewal' {
        $log = Join-Path $TestDrive 'renewal.log'
        [IO.File]::WriteAllText($log, "2026-12-16 10:00:00Z Renewal failed: secret diagnostic`n")
        $context = [pscustomobject]@{
            ConfigPath = (Join-Path $TestDrive 'config.json')
            Configuration = @{ SmallstepCertificateRenewal = @{ Enabled = $true; Targets = @(@{ TaskName = 'Renew'; LogPath = 'renewal.log'; MaxLastRunAgeMinutes = 30 }) } }
            SmallstepTaskProvider = { @{ State = 'Ready'; LastRunTime = [datetime]::Now; LastTaskResult = 0 } }
        }
        $result = Test-SmallstepCertificateRenewal $context
        $result.Status | Should -Be 'Failed'
        ($result | ConvertTo-Json -Depth 8) | Should -Not -Match 'secret diagnostic'
        [IO.File]::AppendAllText($log, "2026-12-16 10:05:00Z Certificate and password-protected PFX were renewed successfully.`n")
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Passed'
        $context.SmallstepTaskProvider = { @{ State = 'Ready'; LastRunTime = [datetime]::Now; LastTaskResult = 1 } }
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Failed'
        $context.SmallstepTaskProvider = { @{ State = 'Disabled'; LastRunTime = [datetime]::Now.AddHours(-1); LastTaskResult = 0 } }
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Failed'
        $context.Configuration.SmallstepCertificateRenewal.Targets[0].LogPath = 'missing.log'
        $context.SmallstepTaskProvider = { @{ State = 'Ready'; LastRunTime = [datetime]::Now; LastTaskResult = 0 } }
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Warning'
    }

    It 'handles disabled checks and invalid configuration' {
        $context = [pscustomobject]@{ Configuration = @{} }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Passed'
        (Test-SmallstepCaService $context).Status | Should -Be 'Passed'
        (Test-SmallstepCertificateExpiry $context).Status | Should -Be 'Passed'
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Passed'
        $context.Configuration = @{
            SmallstepCaHealth = @{ Enabled = $true; Url = 'http://ca.example/health'; TimeoutSeconds = 10 }
            SmallstepCertificateExpiry = @{ Enabled = $true; WarningHours = 2; CriticalHours = 4; TimeoutSeconds = 10 }
            SmallstepCertificateRenewal = @{ Enabled = $true; Targets = @() }
        }
        (Test-SmallstepCaHealth $context).Status | Should -Be 'Failed'
        (Test-SmallstepCertificateExpiry $context).Status | Should -Be 'Failed'
        (Test-SmallstepCertificateRenewal $context).Status | Should -Be 'Failed'
    }

    It 'continues reporting when a Smallstep check fails' {
        $config = Join-Path $TestDrive 'report-config.json'
        @{ SmallstepCaHealth = @{ Enabled = $true; Url = 'http://invalid/health'; TimeoutSeconds = 10 } } |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $config
        $report = Invoke-DailySupportCheck -ConfigPath $config -OutputPath (Join-Path $TestDrive 'reports') -CheckName @('Smallstep CA Health', 'PowerShell Runtime') -PassThru
        $report.OverallStatus | Should -Be 'Failed'
        $report.Checks.Count | Should -Be 2
        Test-Path $report.ReportPaths.JsonPath | Should -BeTrue
        Test-Path $report.ReportPaths.HtmlPath | Should -BeTrue
    }
}
