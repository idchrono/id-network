namespace IdNet.Tests;

/// <summary>Injectable time for clock-driven components (<see cref="IdNet.Core.Dns.DnsForwarder"/> caches and
/// breakers): tests move time forward explicitly — no test sleeps through a real TTL or cooldown window.</summary>
internal sealed class MutatableClock
{
    public DateTime Now_ = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    public DateTime Now() => Now_;
    public void Advance(TimeSpan by) => Now_ += by;
}
