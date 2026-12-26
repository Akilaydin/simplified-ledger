"use client";
import { useEffect, useState, type ClipboardEvent, type FormEvent } from "react";

type Balance = { currency: string; bookedMinor: number; reservedMinor: number; availableMinor: number };
type Suspense = { reference: string; amountMinor: number; status: "Suspense" | "Committed" | "Unwound" };
const euros = (minor: number) => new Intl.NumberFormat("en-US", { style: "currency", currency: "EUR" }).format(minor / 100);

// Previously accepted, non-addressable references must never generate transition URLs.
const addressable = (reference: string) => reference.length >= 1 && reference.length <= 128
  && reference !== "." && reference !== ".." && !/[^A-Za-z0-9._~-]/.test(reference);

function referenceEditError(value: string): string {
  if (value.length > 128) return "Reference can contain at most 128 characters.";
  if (/[^A-Za-z0-9._~-]/.test(value)) return "Use letters, digits, hyphens, underscores, dots or tildes.";
  return "";
}

function minorUnits(value: string): bigint {
  const [whole, fraction = ""] = value.split(/[.,]/);
  return BigInt(whole || "0") * 100n + BigInt(fraction.padEnd(2, "0"));
}

function amountEditError(value: string): string {
  if (/[^0-9.,]/.test(value) || !/^\d*(?:[.,]\d{0,2})?$/.test(value))
    return "Use digits and one decimal separator (. or ,), with up to two decimal places.";
  if (minorUnits(value) > BigInt(Number.MAX_SAFE_INTEGER)) return "Amount is out of range.";
  return "";
}

function amountSubmitError(value: string): string {
  const editError = amountEditError(value);
  if (editError) return editError;
  if (!value) return "Amount is required.";
  if (!/\d/.test(value) || /[.,]$/.test(value)) return "Enter a complete amount.";
  if (minorUnits(value) <= 0n) return "Enter an amount greater than €0.00.";
  return "";
}

// Reject the entire paste rather than stripping or silently truncating its contents.
function checkPaste(event: ClipboardEvent<HTMLInputElement>, check: (value: string) => string, report: (message: string) => void) {
  const input = event.currentTarget;
  const pasted = event.clipboardData.getData("text");
  const next = input.value.slice(0, input.selectionStart ?? 0) + pasted + input.value.slice(input.selectionEnd ?? input.value.length);
  const message = check(next);
  if (message) event.preventDefault();
  report(message ? "Paste rejected. " + message : "");
}

const refreshError = "Could not refresh ledger. Reload the page to retry.";
const unknownOutcome = "Could not confirm the operation result. Reload the page to check the ledger before retrying.";

class RejectedOperation extends Error {}

async function api<T>(path: string, init?: RequestInit): Promise<{ data: T; status: number }> {
  const response = await fetch("/api/" + path, { ...init, cache: "no-store" });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    // These are explicit rejections from the ledger contract, not uncertain transport failures.
    if ([400, 404, 409].includes(response.status) && typeof body?.error === "string")
      throw new RejectedOperation(body.error);
    throw new Error("Ledger request failed.");
  }
  return { data: await response.json() as T, status: response.status };
}

export default function Home() {
  const [balance, setBalance] = useState<Balance | null>(null);
  const [history, setHistory] = useState<Suspense[]>([]);
  const [reference, setReference] = useState("");
  const [amount, setAmount] = useState("");
  const [referenceError, setReferenceError] = useState("");
  const [amountError, setAmountError] = useState("");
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
    refresh().catch(() => setError(refreshError)).finally(() => setBusy(false));
  }, []);

  async function mutate(path: string, body?: { reference: string; amountMinor: number }) {
    setBusy(true);
    setError("");
    setFeedback("");
    let outcomeUnknown = false;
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
        setReferenceError("");
        setAmountError("");
      } else {
        setFeedback(`Reservation ${reservation.reference} ${reservation.status.toLowerCase()}.`);
      }
    } catch (e) {
      if (e instanceof RejectedOperation) {
        setError(e.message);
      } else {
        outcomeUnknown = true;
        setStale(true);
        setError(unknownOutcome);
      }
    } finally {
      if (!outcomeUnknown) {
        try { await refresh(); }
        catch { setError(refreshError); }
      }
      setBusy(false);
    }
  }

  function editReference(value: string) {
    const message = referenceEditError(value);
    setReferenceError(message ? "Input rejected. " + message : "");
    if (!message) setReference(value);
  }

  function editAmount(value: string) {
    const message = amountEditError(value);
    setAmountError(message ? "Input rejected. " + message : "");
    if (!message) setAmount(value);
  }

  function create(event: FormEvent) {
    event.preventDefault();
    if (busy || stale) return;
    setFeedback("");
    setError("");
    const refMessage = referenceError || referenceEditError(reference) || (!reference ? "Reference is required." :
      !addressable(reference) ? "Reference cannot be '.' or '..'." : "");
    const amountMessage = amountError || amountSubmitError(amount);
    setReferenceError(refMessage);
    setAmountError(amountMessage);
    if (refMessage || amountMessage) return;
    void mutate("suspenses", { reference, amountMinor: Number(minorUnits(amount)) });
  }

  return <main>
    <header><span className="eyebrow">EUR / SINGLE LEDGER</span><h1>Simplified Ledger</h1><p>Reserve, commit or release funds.</p></header>
    <section className="balances" aria-label="Balances">
      {([["Booked balance", balance?.bookedMinor], ["Reserved balance", balance?.reservedMinor], ["Available balance", balance?.availableMinor]] as const).map(([label, value]) =>
        <article className="balance" key={label}><h2>{label}</h2><strong>{value === undefined ? "—" : euros(value)}</strong></article>)}
    </section>
    <div role="status" aria-live="polite" className={feedback ? "feedback" : undefined}>{feedback}</div>
    {error && <div role="alert" className="error">{error}</div>}
    <section className="panel"><h2>New reservation</h2>
      <form onSubmit={create} noValidate>
        <label className="reference-label" htmlFor="reference">Reference</label>
        <input className="reference-input" id="reference" required value={reference} onChange={e => editReference(e.target.value)} onPaste={e => checkPaste(e, referenceEditError, setReferenceError)} placeholder="TX-001" aria-describedby="reference-hint" aria-invalid={!!referenceError} />
        <small className={"reference-help" + (referenceError ? " field-error" : "")} id="reference-hint" aria-live="polite">{referenceError || "Unique reservation ID (e.g. TX-001)."}</small>
        <label className="amount-label" htmlFor="amount">Amount</label>
        <div className="amount-input">
          <span className="currency-prefix" id="amount-currency">€</span>
          <input id="amount" required type="text" inputMode="decimal" value={amount} onChange={e => editAmount(e.target.value)} onPaste={e => checkPaste(e, amountEditError, setAmountError)} placeholder="200.00" aria-describedby="amount-currency amount-error" aria-invalid={!!amountError} />
        </div>
        <small className="amount-help field-error" id="amount-error" aria-live="polite">{amountError}</small>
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
      {!history.length && <tr><td colSpan={4}>{!balance ? (busy ? "Loading…" : "Ledger unavailable.") : "No transactions yet."}</td></tr>}</tbody></table></div>
    </section>
  </main>;
}
