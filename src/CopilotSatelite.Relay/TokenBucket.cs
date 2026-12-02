namespace CopilotSatelite.Relay;

// A token bucket. Tokens refill continuously at a fixed rate up to the capacity, which is the largest burst allowed
// after a quiet period. Not thread safe; each pipe direction owns one.
public sealed class TokenBucket
{
	private readonly TimeProvider m_time;
	private readonly double m_capacity;
	private readonly double m_rate;
	private double m_tokens;
	private long m_last;

	// Creates a full bucket. The rate is in tokens per second.
	public TokenBucket(TimeProvider time, double capacity, double rate)
	{
		// Start full so a new pipe can carry its first exchange without delay.
		m_time = time;
		m_capacity = capacity;
		m_rate = rate;
		m_tokens = capacity;
		m_last = time.GetTimestamp();
	}

	// Takes the cost and returns how long the caller must wait before the bucket is back in credit. The cost is
	// always taken, so a cost larger than the capacity is slowed instead of being refused forever.
	public TimeSpan Take(double cost)
	{
		// Refill for the time since the last call, then spend.
		var now = m_time.GetTimestamp();
		m_tokens = Math.Min(m_capacity, m_tokens + (m_time.GetElapsedTime(m_last, now).TotalSeconds * m_rate));
		m_last = now;
		m_tokens -= cost;

		// A debt is repaid at the refill rate.
		return m_tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-m_tokens / m_rate);
	}
}
