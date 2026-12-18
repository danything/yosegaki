// compare.ts が使う受け口。A と B の webhook (HTTP) とメール (SMTP) を受け取って並べておく。
// webhook は /a・/b、SMTP はポートで見分ける。メールは中身 (宛先・件名・本文) に戻してから比べる

export interface Received {
  webhook: string[];
  mail: string[];
}

export const received: Record<"a" | "b", Received> = {
  a: { webhook: [], mail: [] },
  b: { webhook: [], mail: [] },
};

export const WEBHOOK_PORT = 9000;
export const SMTP_PORTS = { a: 2525, b: 2526 } as const;

Bun.serve({
  port: WEBHOOK_PORT,
  async fetch(req) {
    const who = new URL(req.url).pathname === "/a" ? "a" : "b";
    const body = (await req.json()) as { comment: { created_at: string } };
    body.comment.created_at = "*";
    received[who].webhook.push(
      JSON.stringify({ type: req.headers.get("content-type"), body }),
    );
    return new Response("ok");
  },
});

function decodeWords(s: string): string {
  // 並んだ encoded-word の間の空白は捨てる (RFC 2047)
  return s
    .replace(/\?=\s+=\?/g, "?==?")
    .replace(
      /=\?utf-8\?([bq])\?([^?]*)\?=/gi,
      (_, enc: string, text: string) =>
        enc.toLowerCase() === "b"
          ? Buffer.from(text, "base64").toString()
          : decodeQp(text.replace(/_/g, " ")),
    );
}

function decodeQp(s: string): string {
  const bytes = s
    .replace(/=\r?\n/g, "")
    .replace(/=([0-9A-F]{2})/gi, (_, h: string) =>
      String.fromCharCode(Number.parseInt(h, 16)),
    );
  return Buffer.from(bytes, "latin1").toString();
}

function address(s: string): string {
  return (/<([^>]*)>/.exec(s)?.[1] ?? s).trim();
}

/** 1 通を { 差出人・宛先・件名・本文 } にする */
function parse(envelope: { from: string; to: string[] }, data: string): string {
  const raw = data.replace(/\r\n/g, "\n").replace(/^\.\./gm, ".");
  const split = raw.indexOf("\n\n");
  const headers = new Map<string, string>();
  for (const line of raw
    .slice(0, split)
    .replace(/\n[ \t]+/g, " ")
    .split("\n")) {
    const i = line.indexOf(":");
    headers.set(line.slice(0, i).toLowerCase(), line.slice(i + 1).trim());
  }
  let body = raw.slice(split + 2);
  const cte = (headers.get("content-transfer-encoding") ?? "").toLowerCase();
  if (cte === "base64") body = Buffer.from(body, "base64").toString();
  else if (cte === "quoted-printable") body = decodeQp(body);
  return JSON.stringify({
    envelope: { from: envelope.from, to: [...envelope.to].sort() },
    from: address(headers.get("from") ?? ""),
    to: address(headers.get("to") ?? ""),
    subject: decodeWords(headers.get("subject") ?? ""),
    body: body.replace(/\n+$/, ""),
  });
}

// 受けるだけの SMTP。STARTTLS も AUTH も名乗らないので、両方とも平文のまま送ってくる
for (const who of ["a", "b"] as const) {
  Bun.listen<{ buf: string; data: boolean; from: string; to: string[] }>({
    hostname: "0.0.0.0",
    port: SMTP_PORTS[who],
    socket: {
      open(s) {
        s.data = { buf: "", data: false, from: "", to: [] };
        s.write("220 sink\r\n");
      },
      data(s, chunk) {
        s.data.buf += chunk.toString();
        for (;;) {
          if (s.data.data) {
            const end = s.data.buf.indexOf("\r\n.\r\n");
            if (end < 0) return;
            received[who].mail.push(parse(s.data, s.data.buf.slice(0, end)));
            s.data = {
              buf: s.data.buf.slice(end + 5),
              data: false,
              from: "",
              to: [],
            };
            s.write("250 ok\r\n");
            continue;
          }
          const nl = s.data.buf.indexOf("\r\n");
          if (nl < 0) return;
          const line = s.data.buf.slice(0, nl);
          s.data.buf = s.data.buf.slice(nl + 2);
          const verb = line.slice(0, 4).toUpperCase();
          if (verb === "EHLO" || verb === "HELO") s.write("250 sink\r\n");
          else if (verb === "MAIL") {
            s.data.from = address(line.slice(10));
            s.write("250 ok\r\n");
          } else if (verb === "RCPT") {
            s.data.to.push(address(line.slice(8)));
            s.write("250 ok\r\n");
          } else if (verb === "DATA") {
            s.data.data = true;
            s.write("354 go\r\n");
          } else if (verb === "QUIT") {
            s.write("221 bye\r\n");
            s.end();
            return;
          } else s.write("250 ok\r\n");
        }
      },
    },
  });
}
