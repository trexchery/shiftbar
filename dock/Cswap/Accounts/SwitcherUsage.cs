// switcher_usage.py: collecting usage, list and status.
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>_build_accounts_info: one tuple per slot, in rotation order.</summary>
internal sealed record AccountInfo(string Number, string Email, string OrgName, string OrgUuid, bool IsActive, string Creds, string Alias);

internal sealed partial class ClaudeAccountSwitcher
{
    public void SetPollPolicyInputs(double threshold, IReadOnlyList<string>? models) => throw new NotImplementedException();
    public void ClearPollPolicyInputs() => throw new NotImplementedException();
    internal (double Threshold, IReadOnlyList<string> Models) PollInputs() => throw new NotImplementedException();
    internal List<AccountInfo> BuildAccountsInfo(JsonObject? data = null) => throw new NotImplementedException();
    /// <summary>fetch: the slots that may be read over the network now; null: every one that is due.</summary>
    public Dictionary<string, UsageEntry> UsageEntriesByAccount(IReadOnlySet<string>? fetch = null, bool scheduled = false) =>
        throw new NotImplementedException();
    public Dictionary<string, object?> UsageByAccount() => throw new NotImplementedException();
    internal bool SlotTokenDead(string num) => throw new NotImplementedException();
    public JsonObject UsageFetchStamps() => throw new NotImplementedException();
    public AccountsSnapshot AccountsSnapshot(IReadOnlySet<string>? fetch = null) =>
        throw new NotImplementedException();
    public JsonObject? ListAccounts(bool showTokenStatus = false, bool jsonOutput = false) => ListAccounts(showTokenStatus, jsonOutput, null);
    public JsonObject? ListAccounts(bool showTokenStatus, bool jsonOutput, IReadOnlySet<string>? fetch) =>
        throw new NotImplementedException();
    public JsonObject? Status(bool jsonOutput = false) => throw new NotImplementedException();
}
