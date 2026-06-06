@{
    RootModule        = 'Marcato.Workflow.psm1'
    ModuleVersion     = '0.1.0'
    GUID              = 'd2a7e6b1-4c93-4f5a-9b2e-7c1a8f0d3e64'
    Author            = 'Gil Kirkpatrick'
    Description       = 'PowerShell DSL for authoring and running Marcato workflows whose steps are PowerShell scriptblocks. Fork branches run concurrently on a runspace pool.'
    PowerShellVersion = '7.4'
    FunctionsToExport = @('Invoke-Workflow', 'Step', 'Fork', 'Branch', 'Decision', 'When', 'Otherwise')
    CmdletsToExport   = @()
    VariablesToExport = @()
    AliasesToExport   = @()

    PrivateData = @{
        PSData = @{
            Tags         = @('workflow', 'petri-net', 'orchestration', 'parallel', 'runspace')
            LicenseUri   = 'https://github.com/gilsemperis/Marcato/blob/main/LICENSE'
            ProjectUri   = 'https://github.com/gilsemperis/Marcato'
            ReleaseNotes = 'Initial release: Invoke-Workflow DSL (Step/Fork/Branch/Decision/When/Otherwise) running PowerShell steps on a runspace pool, with concurrent fork branches.'
        }
    }
}
