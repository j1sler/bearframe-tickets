# For folders that hold keys. Dot-source it.

# Stops if keys in this folder could get into a git repository or be sent away.
function Assert-KeyFolder([string]$Path) {
    for ($folder = $Path; $folder; $folder = [IO.Path]::GetDirectoryName($folder)) {
        if (Test-Path -LiteralPath (Join-Path $folder '.git')) { throw "$Path is inside the git repository $folder. Keys must not be kept there." }
        # A link could lead into a repository, and a folder that is synchronized would send the keys away.
        if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$folder is a link or a synchronized folder. Choose an ordinary folder for the keys."
        }
    }
}

# Only this account, administrators and Windows itself. What the folder inherited from further up no longer counts, also
# for the files that are in it already.
function Protect-KeyFolder([string]$Path) {
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;$user)", [Security.AccessControl.AccessControlSections]::Access)
    [IO.Directory]::SetAccessControl($Path, $acl)
}
