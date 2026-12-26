// Not needed any more: Shiftbar itself puts each window's short name on its tab (Settings, Agents).
// The file stays because BUN_OPTIONS may still point at it, and Bun programs do not start when it is missing.
// To be rid of both: [Environment]::SetEnvironmentVariable('BUN_OPTIONS', $null, 'User')
