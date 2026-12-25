import type { Metadata } from "next";
import "./globals.css";

export const metadata: Metadata = { title: "Simplified Ledger", description: "EUR ledger and reservations" };
export default function RootLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  return <html lang="en"><body>{children}</body></html>;
}
