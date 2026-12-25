import type { NextRequest } from "next/server";

export const dynamic = "force-dynamic";
async function proxy(request: NextRequest, { params }: { params: Promise<{ path: string[] }> }) {
  const { path } = await params;
  // Only proxy the fixed ledger API; never forward to an arbitrary destination.
  const allowed = (path.length === 1 && ["ledger", "suspenses"].includes(path[0]))
    || (path.length === 3 && path[0] === "suspenses" && ["commit", "unwind"].includes(path[2]));
  if (!allowed) return Response.json({ error: "Unknown API route." }, { status: 404 });
  try {
    const base = process.env.API_INTERNAL_URL || "http://backend:8080";
    const url = base.replace(/\/$/, "") + "/api/" + path.map(encodeURIComponent).join("/");
    const body = request.method === "POST" ? await request.text() : undefined;
    const upstream = await fetch(url, {
      method: request.method, cache: "no-store",
      headers: { "Content-Type": request.headers.get("content-type") || "application/json" },
      body, signal: AbortSignal.timeout(30000)
    });
    return new Response(upstream.body, {
      status: upstream.status, headers: { "Content-Type": upstream.headers.get("content-type") || "application/json", "Cache-Control": "no-store" }
    });
  } catch {
    return Response.json({ error: "Ledger service unavailable." }, { status: 502 });
  }
}
export { proxy as GET, proxy as POST };
