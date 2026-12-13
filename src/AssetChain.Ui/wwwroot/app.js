const TABLES = 8;
const CLUB = "club";
let S = null;
let histAsset = null;

const $ = (id) => document.getElementById(id);
const short = (s) => (s ? s.slice(0, 8) : "-");
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);
const STATUS = { ACTIVE: "AKTYWNA", REDEEMED: "ROZEGRANA" };

async function get(path) {
  const r = await fetch(path);
  return r.ok ? r.json() : null;
}

async function post(path, body) {
  const r = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  return r.json();
}

function log(res, what) {
  const result = res.exit === 0 ? (res.args.includes("--no-send") ? "PREPARED" : "SUCCESS") : res.exit === 2 ? "REJECTED" : "FAILED";
  const reason = (res.output.match(/RESULT: \w+ - (.*?)\s{3}/) || [])[1];
  const div = document.createElement("div");
  div.innerHTML = `${new Date().toLocaleTimeString()} <b>${esc(what)}</b> → <span class="${result}">${result}</span>` +
    (reason ? ` (${esc(reason)})` : "") + `<details><summary class="mono">./ac ${esc(res.args.join(" "))}</summary><pre></pre></details>`;
  div.querySelector("pre").textContent = res.output;
  $("log").prepend(div);
  refresh();
}

async function ac(args, what) {
  const [res] = await post("/api/ac", [args]);
  log(res, what);
}

function labelOf(id) {
  for (const [k, v] of Object.entries(S.labels)) if (v === id) return k;
  return "";
}

function fillSelect(sel, values) {
  const old = sel.value;
  sel.innerHTML = values.map(([v, t]) => `<option value="${esc(v)}">${esc(t)}</option>`).join("");
  if (values.some(([v]) => v === old)) sel.value = old;
}

function renderNodes() {
  $("nodes").innerHTML = S.nodes.map((n) => {
    const st = S.status[n];
    const info = st ? `${st.role} term=${st.term} commit=${st.commitIndex}<br><small>lider: ${esc(st.leader ?? "-")}` +
      (st.blocked.length ? `, odcięty od: ${st.blocked.join(",")}` : "") + "</small>" : "";
    return `<div class="node">Węzeł ${n} <b class="${st ? "up" : "down"}">${st ? "UP" : "DOWN"}</b> ${info}<br>
      <button onclick="cluster('stop-node','${n}')">stop</button><button onclick="cluster('start-node','${n}')">start</button>
      <button onclick="cut('${n}')">odetnij</button><button onclick="ac(['heal'], 'połącz wszystkie węzły')">połącz</button></div>`;
  }).join("");
}

function renderAssets() {
  const ids = new Set();
  S.nodes.forEach((n) => Object.keys(S.assets[n] || {}).forEach((id) => ids.add(id)));
  const up = S.nodes.filter((n) => S.assets[n]);
  let html = `<tr><th>Rezerwacja</th><th>uuid</th><th>Stół</th><th>Termin</th><th>Cena</th>${S.nodes.map((n) => `<th>Węzeł ${n}</th>`).join("")}</tr>`;
  for (const id of ids) {
    const cells = S.nodes.map((n) => S.assets[n]?.[id]);
    const views = cells.filter((c) => c).map((c) => c.owner + c.status);
    const any = cells.find((c) => c);
    const diff = new Set(views).size > 1 || views.length < up.length;
    html += `<tr class="click ${diff ? "diff" : ""}" onclick="showHistory('${id}')">
      <td><b>${esc(labelOf(id))}</b></td><td class="mono">${short(id)}</td><td>${esc(any.table)}</td><td>${esc(any.slot)}</td>
      <td>${any.price ? esc(any.price) + " zł" : "-"}</td>
      ${cells.map((c) => (c ? `<td>${esc(c.owner)} <span class="${c.status}">${STATUS[c.status]}</span></td>` : "<td>-</td>")).join("")}</tr>`;
  }
  $("assets").innerHTML = html;
  fillSelect($("opAsset"), [...ids].map((id) => [id, `${labelOf(id)} ${short(id)}`]));

  const first = S.assets[up[0]] || {};
  $("tables").innerHTML = Array.from({ length: TABLES }, (_, i) => {
    const booked = Object.values(first).filter((a) => a.table === String(i + 1) && a.status === "ACTIVE")
      .map((a) => `${esc(a.slot.split(" ")[1])} ${esc(a.owner)}`);
    return `<div class="felt"><b>Stół ${i + 1}</b><br>${booked.join("<br>") || "wolny"}</div>`;
  }).join("");
}

function renderUsers() {
  $("users").textContent = S.users.length ? "portfele (wallet/): " + S.users.join(", ") : `brak użytkowników, najpierw dodaj '${CLUB}'`;
  const people = S.users.filter((u) => u !== CLUB).map((u) => [u, u]);
  document.querySelectorAll(".userSel").forEach((sel) => fillSelect(sel, sel.id === "opSignAs" ? S.users.map((u) => [u, u]) : people));
  document.querySelectorAll(".nodeSel").forEach((sel) => fillSelect(sel, S.nodes.map((n) => [n, n])));
}

function renderSaved() {
  const nodeOpts = S.nodes.map((n) => `<option>${n}</option>`).join("");
  $("saved").innerHTML = S.saved.length === 0 ? "<tr><td>brak, użyj pola 'Zapisz operację jako'</td></tr>" :
    S.saved.map((f, i) => `<tr><td><input type="checkbox" class="raceChk" value="${i}"></td>
      <td class="mono">${esc(f)}</td><td><select id="node_${i}">${nodeOpts}</select></td>
      <td><button onclick="resend(${i})">wyślij</button></td></tr>`).join("");
}

async function refresh() {
  const savedBefore = S ? S.saved.join() : null;
  const local = await get("/api/local");
  const status = {}, assets = {};
  await Promise.all(local.nodes.map(async (n) => {
    status[n] = await get(`/api/node/${n}/status`);
    const list = await get(`/api/node/${n}/assets`);
    if (list) assets[n] = Object.fromEntries(list.map((a) => [a.id, a]));
  }));
  S = { ...local, status, assets };
  renderNodes();
  renderUsers();
  renderAssets();
  if (savedBefore !== S.saved.join()) renderSaved();
  if (histAsset) showHistory(histAsset, false);
}

async function addUser() {
  const name = $("newUser").value.trim();
  await ac(["register", name], `rejestracja ${name}`);
  $("newUser").value = "";
}

async function issue() {
  const to = $("issueTo").value, label = $("issueLabel").value.trim(), table = $("issueTable").value;
  const slot = `${$("issueDay").value} ${$("issueFrom").value}-${$("issueTo2").value}`;
  const args = ["issue", to, "--table", table, "--slot", slot];
  if ($("issuePrice").value) args.push("--price", $("issuePrice").value);
  if (label) args.push("--label", label);
  await ac(args, `rezerwacja stołu ${table} (${slot}) dla ${to}`);
}

async function doOp() {
  const type = $("opType").value, asset = $("opAsset").value, from = $("opFrom").value, to = $("opTo").value, mode = $("opMode").value;
  const args = type === "redeem" ? ["redeem", asset, from] : ["transfer", asset, from, to];
  args.push("--node", $("opNode").value);
  if (mode === "nosign") args.push("--unsigned");
  if (mode === "signas") args.push("--sign-as", $("opSignAs").value);
  if ($("opSave").value.trim()) args.push("--save", $("opSave").value.trim() + ".op.json");
  if ($("opDry").checked) args.push("--no-send");
  const desc = type === "redeem" ? `gra na ${labelOf(asset)} (${from})` : `przekazanie ${labelOf(asset)} ${from} → ${to}`;
  const extra = mode === "nosign" ? " (bez podpisu)" : mode === "signas" ? ` (podpis: ${$("opSignAs").value})` : "";
  await ac(args, desc + extra);
  $("opSave").value = "";
}

async function resend(i) {
  await ac(["submit", S.saved[i], "--node", $("node_" + i).value], `ponowne wysłanie ${S.saved[i]}`);
}

async function raceSelected() {
  const picked = [...document.querySelectorAll(".raceChk:checked")].map((c) => +c.value);
  if (picked.length < 2) return log({ exit: 1, args: [], output: "" }, "zaznacz co najmniej 2 operacje i wybierz różne węzły");
  const res = await post("/api/ac", picked.map((i) => ["submit", S.saved[i], "--node", $("node_" + i).value]));
  res.forEach((r) => log(r, `wyścig: ${r.args[1]} → węzeł ${r.args[3]}`));
}

async function cut(n) {
  const others = S.nodes.filter((x) => x !== n).join(",");
  await ac(["partition", `${n}|${others}`], `odetnij węzeł ${n}`);
}

async function cluster(action, n) {
  log(await post("/api/cluster", [action, n]), `${action} ${n}`);
}

async function showHistory(id, scroll = true) {
  histAsset = id;
  const node = S.nodes.find((n) => S.assets[n]) || S.nodes[0];
  const h = (await get(`/api/node/${node}/assets/${id}/history`)) || [];
  $("histTitle").textContent = `${labelOf(id)} ${id} (węzeł ${node})`;
  $("history").innerHTML = "<tr><th>#</th><th>Typ</th><th>Od</th><th>Do</th><th>opId</th><th>hash</th></tr>" +
    h.map((e, i) => `<tr><td>${i + 1}</td><td>${e.type}</td><td>${esc(e.from || "-")}</td><td>${esc(e.to || "-")}</td>
      <td class="mono">${e.opId}</td><td class="mono">${e.hash.slice(0, 16)}</td></tr>`).join("");
  if (scroll) $("history").scrollIntoView({ behavior: "smooth" });
}

fillSelect($("issueTable"), Array.from({ length: TABLES }, (_, i) => [String(i + 1), `Stół ${i + 1}`]));
$("issueDay").value = new Date().toISOString().slice(0, 10);
refresh();
setInterval(refresh, 2000);
