# ContextColony Stop hook for Claude Code (Windows PowerShell 5.1+ / PowerShell 7+).
#
# Default (CONTEXTCOLONY_STOP_MODE unset or "notify"): non-blocking reminder shown to the user.
# "nudge": asks Claude once per session to call submit_task_learning; never when stop_hook_active is true,
# never more than once per session (cannot loop).
#
# Never fails the session: all errors are swallowed and the script exits 0.
$ErrorActionPreference = 'SilentlyContinue'
try {
    $raw = ''
    try { $raw = [Console]::In.ReadToEnd() } catch { }
    $mode = if ($env:CONTEXTCOLONY_STOP_MODE) { $env:CONTEXTCOLONY_STOP_MODE } else { 'notify' }

    if ($mode -eq 'nudge') {
        $data = $null
        try { $data = $raw | ConvertFrom-Json } catch { }
        if ($data -and -not $data.stop_hook_active -and $data.session_id) {
            $session = ($data.session_id -replace '[^A-Za-z0-9_-]', '')
            $marker = Join-Path ([IO.Path]::GetTempPath()) "contextcolony-stop-$session"
            if (-not (Test-Path $marker)) {
                try { New-Item -ItemType File -Path $marker | Out-Null } catch { }
                $out = @{
                    decision = 'block'
                    reason   = 'Before finishing: if this task produced knowledge useful to future engineers or agents (decisions, gotchas, business rules, fixes), call the ContextColony submit_task_learning tool with a summary and evidence file paths, and submit_knowledge_feedback for entries that helped or misled you. If nothing is worth recording, simply finish.'
                }
                [Console]::Out.Write(($out | ConvertTo-Json -Compress))
            }
        }
        exit 0
    }

    $msg = @{ systemMessage = 'Reminder: if this task produced reusable knowledge, ask Claude to call submit_task_learning (and submit_knowledge_feedback) so ContextColony can share it.' }
    [Console]::Out.Write(($msg | ConvertTo-Json -Compress))
} catch { }
exit 0
