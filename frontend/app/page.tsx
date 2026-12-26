"use client";
import { useEffect, useState, type FormEvent } from "react";

type Balance = { currency: string; bookedMinor: number; reservedMinor: number; availableMinor: number };
type Suspense = { reference: string; amountMinor: number; status: "Suspense" | "Committed" | "Unwound" };
const euros = (minor: number) => new Intl.NumberFormat("en-US", { style: "currency", currency: "EUR" }).format(minor / 100);

// Previously accepted, non-addressable references must never generate transition URLs.
const addressable = (reference: string) => reference.length >= 1 && reference.length <= 128
  && reference !== "." && reference !== ".." && !/[^A-Za-z0-9._~-]/.test(reference);

function cents(input: string): number {
  const match = /^(\d+)(?:[.,](\d{1,2}))?$/.exec(input.trim());
  if (!match) throw new Error("Enter a positive amount in euros, with at most two decimal places.");
  const value = BigInt(match[1]) * 100n + BigInt((match[2] ?? "").padEnd(2, "0"));
  if (value <= 0n) throw new Error("Enter an amount greater than €0.00.");
  if (value > BigInt(Number.MAX_SAFE_INTEGER)) throw new Error("Amount is out of range.");
  return Number(value);
}

async function api<T>(path: string, init?: RequestInit): Promise<{ data: T; status: number }> {
  const response = await fetch("/api/" + path, { ...init, cache: "no-store" });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new Error(body?.error || "Request failed (" + response.status + ").");
  }
  return { data: await response.json() as T, status: response.status };
}

export default function Home() {
  const [balance, setBalance] = useState<Balance | null>(null);
  const [history, setHistory] = useState<Suspense[]>([]);
  const [reference, setReference] = useState("");
  const [amount, setAmount] = useState("");
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState("");
  const [feedback, setFeedback] = useState("");
  const [stale, setStale] = useState(false);

  async function refresh() {
    try {
      const [nextBalance, nextHistory] = await Promise.all([
        api<Balance>("ledger"), api<Suspense[]>("suspenses")
      ]);
      setBalance(nextBalance.data);
      setHistory(nextHistory.data);
      setStale(false);
    } catch (e) {
      setStale(true);
      throw e;
    }
  }

  useEffect(() => {
    refresh().catch(e => setError(String(e.message ?? e))).finally(() => setBusy(false));
  }, []);

  async function mutate(path: string, body?: { reference: string; amountMinor: number }) {
    setBusy(true);
    setError("");
    setFeedback("");
    try {
      const { data: reservation, status } = await api<Suspense>(path, { method: "POST", ...(body ? {
        headers: { "Content-Type": "application/json" }, body: JSON.stringify(body)
      } : {}) });
      if (body) {
        setFeedback(status === 201
          ? `Reservation ${reservation.reference} created.`
          : `Reservation ${reservation.reference} already exists (${reservation.status}). No balance changes.`);
        setReference("");
        setAmount("");
      } else {
        setFeedback(`Reservation ${reservation.reference} ${reservation.status.toLowerCase()}.`);
      }
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      try { await refresh(); }
      catch { setError(previous => (previous ? previous + " " : "") + "Could not refresh ledger. Reload to see current state."); }
      setBusy(false);
    }
  }

  function create(event: FormEvent) {
    event.preventDefault();
    if (busy || stale) return;
    setFeedback("");
    setError("");
    try {
      if (!reference.trim()) throw new Error("Reference is required.");
      void mutate("suspenses", { reference, amountMinor: cents(amount) });
    } catch (e) { setError(e instanceof Error ? e.message : String(e)); }
  }

  return <main>
    <header><span className="eyebrow">EUR / SINGLE LEDGER</span><h1>Simplified Ledger</h1><p>Reserve, commit or release funds.</p></header>
    <section className="balances" aria-label="Balances">
      {([["Booked balance", balance?.bookedMinor], ["Reserved balance", balance?.reservedMinor], ["Available balance", balance?.availableMinor]] as const).map(([label, value]) =>
        <article className="balance" key={label}><h2>{label}</h2><strong>{value === undefined ? "—" : euros(value)}</strong></article>)}
    </section>
    <div role="status" aria-live="polite" className={feedback ? "feedback" : undefined}>{feedback}</div>
    {error && <div role="alert" className="error">{error}</div>}
    {stale && <p role="status">Displayed data may be out of date. Reload the page to retry.</p>}
    <section className="panel"><h2>New reservation</h2>
      <form onSubmit={create}>
        <label className="reference-label" htmlFor="reference">Reference</label>
        <input className="reference-input" id="reference" required value={reference} onChange={e => setReference(e.target.value)} placeholder="TX-001" aria-describedby="reference-hint reference-format" />
        <div className="reference-help">
          <p id="reference-hint">Choose a unique ID for this reservation (e.g. TX-001). Reuse it to safely retry the same reservation.</p>
          <small id="reference-format">1–128 characters: A–Z, a–z, 0–9, - _ . ~ (not . or ..)</small>
        </div>
        <label className="amount-label" htmlFor="amount">Amount</label>
        <input className="amount-input" id="amount" required type="text" inputMode="decimal" value={amount} onChange={e => setAmount(e.target.value)} placeholder="200.00" aria-describedby="amount-hint" />
        <small className="amount-help" id="amount-hint">EUR</small>
        <button type="submit" disabled={busy || stale}>Create suspense</button>
      </form>
    </section>
    <section className="panel"><h2>Transaction history</h2>
      <div className="table-scroll"><table><thead><tr><th>Reference</th><th>Amount</th><th>Status</th><th>Actions</th></tr></thead>
      <tbody>{history.map(row => <tr key={row.reference}><td>{row.reference}</td><td>{euros(row.amountMinor)}</td>
        <td><span className={"status " + row.status.toLowerCase()}>{row.status}</span></td>
        <td>{row.status === "Suspense" ? (addressable(row.reference) ? <div className="actions">
          <button disabled={busy || stale} onClick={() => void mutate("suspenses/" + encodeURIComponent(row.reference) + "/commit")}>Commit</button>
          <button className="secondary" disabled={busy || stale} onClick={() => void mutate("suspenses/" + encodeURIComponent(row.reference) + "/unwind")}>Unwind</button>
        </div> : "Unsupported legacy reference — operator reconciliation required.") : "—"}</td></tr>)}
      {!history.length && <tr><td colSpan={4}>{busy && !balance ? "Loading…" : "No transactions yet."}</td></tr>}</tbody></table></div>
    </section>
  </main>;
}
