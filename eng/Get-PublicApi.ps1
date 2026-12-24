#requires -Version 7.2
# Enumerate declared public API from NuGet metadata. Use the Roslyn reader bundled with
# pwsh so the SDK and its dependencies are never loaded or executed by the inspector.
param([Parameter(Mandatory)][string[]]$Package)
$ErrorActionPreference = 'Stop'

function Get-PublicSymbols([Microsoft.CodeAnalysis.INamespaceOrTypeSymbol]$Parent) {
    foreach ($member in ([Microsoft.CodeAnalysis.INamespaceOrTypeSymbol]$Parent).GetMembers()) {
        $kind = ([Microsoft.CodeAnalysis.ISymbol]$member).Kind
        if ($kind -eq 'Namespace') {
            Get-PublicSymbols $member
            continue
        }
        if (([Microsoft.CodeAnalysis.ISymbol]$member).DeclaredAccessibility -ne 'Public') { continue }
        $name = ([Microsoft.CodeAnalysis.ISymbol]$member).Name
        if ($kind -eq 'Field' -and $name -eq 'value__') { continue } # Enum storage
        $extension = $false
        $returns = $null
        if ($kind -eq 'Method') {
            $kind = ([Microsoft.CodeAnalysis.IMethodSymbol]$member).MethodKind
            if ($kind -in 'PropertyGet', 'PropertySet', 'EventAdd', 'EventRemove') { continue }
            $extension = ([Microsoft.CodeAnalysis.IMethodSymbol]$member).IsExtensionMethod
            $returns = ([Microsoft.CodeAnalysis.IMethodSymbol]$member).ReturnType.ToString()
        }
        $attributes = ([Microsoft.CodeAnalysis.ISymbol]$member).GetAttributes()
        if ($attributes.Where({ $_.AttributeClass.ToString() -eq 'System.Runtime.CompilerServices.CompilerGeneratedAttribute' }).Count) {
            continue
        }
        [pscustomobject]@{
            Framework = $tfm
            Package = $id
            Kind = $kind.ToString()
            Name = $name
            Id = ([Microsoft.CodeAnalysis.ISymbol]$member).GetDocumentationCommentId()
            Extension = $extension
            Returns = $returns
        }
        if ($kind -eq 'NamedType') { Get-PublicSymbols $member }
    }
}

foreach ($tfm in 'net462', 'netstandard2.0', 'net8.0') {
    $references = @(foreach ($path in $Package) {
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $path).Path)
        try {
            $entry = @($zip.Entries | Where-Object FullName -Like "lib/$tfm/GlobalPay.*.dll")
            if ($entry.Count -ne 1) { throw "Expected one $tfm SDK assembly in $path" }
            $stream = $entry[0].Open()
            $buffer = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($buffer)
                $buffer.Position = 0
                [Microsoft.CodeAnalysis.MetadataReference]::CreateFromStream($buffer)
            } finally { $stream.Dispose(); $buffer.Dispose() }
        } finally { $zip.Dispose() }
    })
    $compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('PublicApi').AddReferences(
        [Microsoft.CodeAnalysis.MetadataReference[]]$references)
    foreach ($reference in $references) {
        $assembly = $compilation.GetAssemblyOrModuleSymbol($reference)
        $id = ([Microsoft.CodeAnalysis.ISymbol]$assembly).Name
        Get-PublicSymbols ([Microsoft.CodeAnalysis.IAssemblySymbol]$assembly).GlobalNamespace
    }
}
