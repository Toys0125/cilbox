using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Cilbox
{
	// One ledger per Cilbox. Absolute CPU timestamps never cross OS threads.
	internal sealed class CilboxExecutionBudget
	{
		internal sealed class ThreadState
		{
			internal long Instructions; // Written only by the executing thread.
			internal readonly List<Activation> Active = new List<Activation>();
			internal readonly List<Activation> Scopes = new List<Activation>();
		}

		internal sealed class Activation
		{
			internal CilboxExecutionBudget Budget;
			internal ThreadState Thread;
			internal ICilboxThreadCpuClock Clock;
			internal CilboxMethod Method;
			internal int Depth;
			internal long LastCpu;
			internal long SampledWall;
			internal long LastInstructions;
			internal long CallCpu;
			// Only the executing thread reads/writes these fast-path caches.
			internal long GateWallStart;
			internal long GateWallDelay;
			internal long GateLimitUs;
		}

		[ThreadStatic] private static ThreadState currentThread;
		internal static ThreadState CurrentThreadState =>
			currentThread ?? (currentThread = new ThreadState());

		// Tests replace these only while all scopes are idle.
		internal static Action ClockPreparation = CilboxThreadCpuClock.EnsurePreparedForExecution;
		internal static Func<ICilboxThreadCpuClock> ClockFactory = CilboxThreadCpuClock.OpenCurrentThread;
		internal static Func<long> WallTimestampProvider = Stopwatch.GetTimestamp;
		internal static long WallFrequency = Stopwatch.Frequency;

		private readonly Cilbox owner;
		private readonly object sync = new object();
		private readonly List<Activation> active = new List<Activation>();
		private long usedNanoseconds;
		private long instructions;
		private int depth;
		// Any ledger update invalidates the gate. Only the sole active thread
		// can revalidate its own caches; foreign snapshots leave them invalid.
		private int gateValid;
		private bool exhausted;
		private long exhaustedNanoseconds;
		private long exhaustedLimitNanoseconds;
		private string clockFailure;
		private string clockDescription = "Not sampled";
		private string cpuClockDescription;
		private string wallClockDescription;

		internal CilboxExecutionBudget(Cilbox owner)
		{
			this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
		}

		internal long CurrentFrameCpuNanoseconds { get { lock (sync) return usedNanoseconds; } }
		internal int ActiveDepth { get { lock (sync) return depth; } }
		internal string ClockDescription { get { lock (sync) return clockDescription; } }

		internal void Enter(CilboxMethod method)
		{
			// Calibration and retries finish before any accounting scope exists.
			ClockPreparation();
			ThreadState thread = CurrentThreadState;
			if (thread.Active.Count == 0) thread.Instructions = 0;
			Exception pending = SettleThread(thread, method, 0);
			if (pending != null) throw pending;

			Activation entry = null;
			lock (sync)
			{
				SampleAllLocked();
				pending = FailureLocked(method, 0);
				if (pending == null)
				{
					for (int i = 0; i < active.Count; ++i)
						if (ReferenceEquals(active[i].Thread, thread)) { entry = active[i]; break; }

					if (entry == null)
					{
						ICilboxThreadCpuClock clock = ClockFactory();
						try
						{
							long wall = WallTimestampProvider();
							if (!clock.TryReadNanoseconds(out long cpu) || cpu < 0)
								throw new InvalidOperationException("Unable to initialize Cilbox execution clock: " + clock.Name);
							entry = new Activation
							{
								Budget = this, Thread = thread, Clock = clock, Method = method,
								LastCpu = cpu, LastInstructions = thread.Instructions, SampledWall = wall
							};
							active.Add(entry);
							ObserveClockLocked(clock);
						}
						catch
						{
							clock.Dispose();
							throw;
						}
					}
					++entry.Depth;
					++depth;
				}
				PublishLocked();
			}
			if (pending != null) throw pending;
			if (entry.Depth == 1) thread.Active.Add(entry);
			thread.Scopes.Add(entry);
		}

		internal static void Checkpoint(CilboxMethod method, int pc)
		{
			Checkpoint(currentThread, method, pc);
		}

		// InterpretInner caches ThreadState to avoid a TLS lookup every 64 instructions.
		internal static void Checkpoint(ThreadState thread, CilboxMethod method, int pc)
		{
			if (thread == null) return;
			Exception failure = SettleThread(thread, method, pc, force: false);
			if (failure != null) throw failure;
		}

		// On exception unwind, enforce=false records the overrun without replacing
		// the original exception. The matching scope is removed in either case.
		internal long Exit(bool enforce)
		{
			ThreadState thread = currentThread;
			if (thread == null || thread.Scopes.Count == 0)
				throw new InvalidOperationException("Unbalanced Cilbox execution-budget exit.");
			Activation entry = thread.Scopes[thread.Scopes.Count - 1];
			if (!ReferenceEquals(entry.Budget, this))
				throw new InvalidOperationException("Cilbox execution-budget scopes must exit in stack order.");

			Exception pending = null;
			long elapsed = 0;
			try
			{
				pending = SettleThread(thread, entry.Method, 0);
			}
			finally
			{
				lock (sync)
				{
					Interlocked.Exchange(ref gateValid, 0);
					--depth;
					if (--entry.Depth == 0)
					{
						elapsed = entry.CallCpu;
						active.Remove(entry);
					}
					PublishLocked();
				}
				thread.Scopes.RemoveAt(thread.Scopes.Count - 1);
				if (entry.Depth == 0)
				{
					thread.Active.Remove(entry);
					try { entry.Clock.Dispose(); }
					catch (Exception error)
					{
						if (pending == null) pending = new InvalidOperationException(
							"Unable to close Cilbox execution clock: " + entry.Clock.Name, error);
					}
				}
			}
			if (enforce && pending != null) throw pending;
			return elapsed;
		}

		// Bound readers settle workers before rotation, so their old-frame CPU
		// cannot be charged again at the next checkpoint.
		internal long ResetFrame()
		{
			lock (sync)
			{
				SampleAllLocked();
				long completed = usedNanoseconds;
				usedNanoseconds = 0;
				instructions = 0;
				// An active overrun survives rotation until its scope observes it.
				if (depth == 0 && !owner.disabled)
				{
					exhausted = false;
					exhaustedNanoseconds = exhaustedLimitNanoseconds = 0;
				}
				PublishLocked();
				return completed;
			}
		}

		private static Exception SettleThread(ThreadState thread, CilboxMethod method, int pc, bool force = true)
		{
			Exception pending = null;
			long now = force ? 0 : WallTimestampProvider();
			// One activation per distinct box: A -> B -> A charges A once and B
			// once. Continue settling every owner even when one has failed.
			for (int i = 0; i < thread.Active.Count; ++i)
			{
				Activation entry = thread.Active[i];
				CilboxExecutionBudget budget = entry.Budget;
				long elapsed = unchecked(now - entry.GateWallStart);
				// Wall time is an inexpensive gate; only a CPU sample proves expiry.
				if (!force && Volatile.Read(ref budget.gateValid) != 0 &&
					entry.GateLimitUs == budget.owner.timeoutLengthUs &&
					elapsed >= 0 && elapsed < entry.GateWallDelay)
					continue;

				lock (budget.sync)
				{
					// Sample after locking: a foreign frame snapshot may have
					// advanced LastCpu while we waited. Include sibling native work.
					budget.SampleAllLocked();
					budget.PublishLocked();
					if (pending == null) pending = budget.FailureLocked(method, pc);
				}
			}
			return pending;
		}

		private void SampleAllLocked()
		{
			Interlocked.Exchange(ref gateValid, 0);
			for (int i = 0; i < active.Count; ++i) SampleLocked(active[i]);
			long limit = BudgetNanoseconds(owner.timeoutLengthUs);
			if (!exhausted && (limit == 0 || usedNanoseconds > limit))
			{
				exhaustedNanoseconds = usedNanoseconds;
				exhaustedLimitNanoseconds = limit;
				exhausted = true;
			}
		}

		private void SampleLocked(Activation entry)
		{
			if (clockFailure != null) return;
			try
			{
				long wall = WallTimestampProvider();
				if (!entry.Clock.TryReadNanoseconds(out long cpu) || cpu < entry.LastCpu)
				{
					clockFailure = "Cilbox execution clock failed or moved backwards: " + entry.Clock.Name;
					return;
				}
				long delta = cpu - entry.LastCpu;
				entry.LastCpu = cpu;
				entry.SampledWall = wall;
				entry.CallCpu = SaturatingAdd(entry.CallCpu, delta);
				usedNanoseconds = SaturatingAdd(usedNanoseconds, delta);
				long currentInstructions = Volatile.Read(ref entry.Thread.Instructions);
				long instructionDelta = currentInstructions - entry.LastInstructions;
				if (instructionDelta > 0) instructions = SaturatingAdd(instructions, instructionDelta);
				entry.LastInstructions = currentInstructions;
			}
			catch (Exception error)
			{
				// Never switch an established CPU-clock origin to wall time.
				clockFailure = "Cilbox execution clock failed (" + entry.Clock.Name + "): " + error.Message;
			}
		}

		private Exception FailureLocked(CilboxMethod method, int pc)
		{
			if (clockFailure != null) return new InvalidOperationException(clockFailure);
			if (!exhausted) return null;
			if (method?.parentClass == null || !ReferenceEquals(method.parentClass.box, owner))
			{
				method = active.Count == 0 ? null : active[0].Method;
				pc = 0; // The current instruction belongs to another box.
			}
			return new CilboxCpuBudgetTimeoutException(owner, method, pc,
				exhaustedNanoseconds, exhaustedLimitNanoseconds, clockDescription);
		}

		private void PublishLocked()
		{
			if (!exhausted && clockFailure == null && active.Count == 1 &&
				ReferenceEquals(active[0].Thread, currentThread))
			{
				Activation entry = active[0];
				long limitUs = owner.timeoutLengthUs;
				long remaining = Math.Max(0, BudgetNanoseconds(limitUs) - usedNanoseconds);
				// Leave room for ordinary relative clock-rate and rounding error.
				long conservative = Math.Max(0, remaining - remaining / 100 - Math.Min(remaining, 2000));
				double delay = Math.Floor(conservative * (WallFrequency / 1_000_000_000.0));
				entry.GateWallStart = entry.SampledWall;
				entry.GateWallDelay = delay >= long.MaxValue ? long.MaxValue : (long)delay;
				entry.GateLimitUs = limitUs;
				Volatile.Write(ref gateValid, 1);
			}

			owner.interpreterAccountingDepth = (uint)depth;
			owner.interpreterAccountingCumulitiveTicks = usedNanoseconds;
			owner.interpreterInstructionsCount = instructions;
			owner.interpreterTicksInUs = 1000; // Compatibility diagnostics use nanoseconds.
			owner.interpreterAccountingDropDead = 0; // No shared absolute CPU deadline exists.
		}

		private void ObserveClockLocked(ICilboxThreadCpuClock clock)
		{
			if (clock.IsCpuTime) cpuClockDescription = clock.Name;
			else wallClockDescription = clock.Name;
			// Keep mixed-mode history across frames so previous fallback charges
			// cannot later be described as pure CPU time.
			clockDescription = cpuClockDescription != null && wallClockDescription != null
				? "Mixed execution clocks since initialization: " + cpuClockDescription + "; " + wallClockDescription
				: cpuClockDescription ?? wallClockDescription;
		}

		private static long BudgetNanoseconds(long microseconds)
		{
			if (microseconds <= 0) return 0;
			return microseconds > long.MaxValue / 1000 ? long.MaxValue : microseconds * 1000;
		}

		private static long SaturatingAdd(long value, long delta)
		{
			return delta > long.MaxValue - value ? long.MaxValue : value + delta;
		}
	}

	internal sealed class CilboxCpuBudgetTimeoutException : CilboxInterpreterTimeoutException
	{
		internal Cilbox Owner { get; }
		internal CilboxCpuBudgetTimeoutException(Cilbox owner, CilboxMethod method, int pc,
			long chargedNanoseconds, long limitNanoseconds, string clock)
			: base("Script execution budget exceeded (" + chargedNanoseconds / 1000 + "/" +
				limitNanoseconds / 1000 + " us; " + clock + ")",
				method?.parentClass?.className ?? "<Cilbox>",
				method?.methodName ?? "<entry>", pc)
		{
			Owner = owner;
		}
	}
}
