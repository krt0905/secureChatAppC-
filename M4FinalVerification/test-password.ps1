param([string]$Username = 'm4final_a', [string]$Password)
$saltHex = '3274e47ef9b055257337430963227ca6'
$salt = [byte[]](0..($saltHex.Length/2-1) | ForEach-Object { [Convert]::ToByte($saltHex.Substring($_*2,2),16) })
$derive = [System.Security.Cryptography.Rfc2898DeriveBytes]::new(
    [Text.Encoding]::UTF8.GetBytes($Password), $salt, 600000,
    [System.Security.Cryptography.HashAlgorithmName]::SHA256)
$hex = ($derive.GetBytes(32) | ForEach-Object { $_.ToString('x2') }) -join ''
Set-Content -Path "$PSScriptRoot\check-pw.sql" -Value "SELECT CASE WHEN EXISTS (SELECT 1 FROM accounts WHERE username='$Username' AND password_hash = decode('$hex','hex')) THEN 'MATCH' ELSE 'no' END AS result;"
$env:PGPASSWORD='nhom9@123_abc'
& 'C:\Users\aha7hc\MyFolder\App\postgresql\bin\psql.exe' -h localhost -U postgres -d securechat_test -f "$PSScriptRoot\check-pw.sql"
