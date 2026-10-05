using System.Text.RegularExpressions;

namespace IdNet.Client.Tunnel;

/// <summary>The one rule-pattern generator for captured domains (plan exit-node-domain-capture): the web API's suggested
/// patterns, the CLI's capture import and any future surface all call this, so UI, file and rules can never disagree.
/// For a name <c>d</c> it yields <c>(?:^|\.)d$</c>: matches <c>d</c> itself and ANY subdomain of it — but never a parent or
/// sibling that merely ends in the same characters (<c>x.com</c> must not catch <c>notx.com</c>).</summary>
public static class DomainRulePatterns
{
    /// <summary>The rule pattern for one captured domain. Input is normalized like every name this client observes:
    /// trailing dot trimmed, lowercased (DNS has no case) — so the same name always yields the same pattern.</summary>
    public static string For(string domain) =>
        "(?:^|\\.)" + Regex.Escape((domain ?? "").TrimEnd('.').ToLowerInvariant()) + "$";
}
