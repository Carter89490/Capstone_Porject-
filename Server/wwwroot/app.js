/* FileGuard portal: page behaviour. Plain JavaScript, no libraries. Data comes from the
   portal API (docs/api-contract.md); the layout follows docs/web-portal-prototype.md. */
(function () {
  "use strict";

  var state = { username: "", role: "viewer", csrf: "", clients: [], tz: "utc" };
  try { state.tz = localStorage.getItem("fg-tz") === "local" ? "local" : "utc"; } catch (e) { /* ignore */ }

  var ERROR_TEXT = {
    LOCKED: "File was in use by another process on both attempts.",
    PERMISSION_DENIED: "The client account is not allowed to read the file.",
    NOT_FOUND: "File disappeared between listing and hashing.",
    UNREADABLE: "Read failed for another reason (I/O error, bad sector).",
    DIR_UNREADABLE: "The client could not list this folder. Known files under it stay active.",
    DIR_NOT_FOUND: "A root folder from the client config does not exist."
  };

  /* ---------------- Helpers ---------------- */
  function $(id) { return document.getElementById(id); }
  function esc(s) {
    return String(s === null || s === undefined ? "" : s).replace(/[&<>"']/g, function (c) {
      return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c];
    });
  }
  function enc(s) { return encodeURIComponent(s); }
  function pad(n) { return n < 10 ? "0" + n : "" + n; }
  function parts(unix) {
    var d = new Date(unix * 1000);
    return state.tz === "utc"
      ? { y: d.getUTCFullYear(), mo: d.getUTCMonth() + 1, d: d.getUTCDate(), h: d.getUTCHours(), mi: d.getUTCMinutes() }
      : { y: d.getFullYear(), mo: d.getMonth() + 1, d: d.getDate(), h: d.getHours(), mi: d.getMinutes() };
  }
  function fmtDate(unix) {
    if (!unix) return "";
    var p = parts(unix);
    return p.y + "-" + pad(p.mo) + "-" + pad(p.d) + " " + pad(p.h) + ":" + pad(p.mi) + (state.tz === "utc" ? " UTC" : "");
  }
  function fmtShort(unix) {
    var p = parts(unix);
    return pad(p.mo) + "/" + pad(p.d) + " " + pad(p.h) + ":" + pad(p.mi);
  }
  function fmtDuration(sec) { return Math.floor(sec / 60) + "m " + pad(sec % 60) + "s"; }
  function fmtSize(kib) { return kib === null || kib === undefined ? "" : kib >= 1024 ? (kib / 1024).toFixed(1) + " MiB" : kib + " KiB"; }
  function isErrorCode(h) { return !!h && !/^[0-9a-f]{64}$/.test(h); }
  function clientById(id) { return state.clients.filter(function (c) { return c.clientId === id; })[0]; }
  function cssVar(name) { return getComputedStyle(document.documentElement).getPropertyValue(name).trim(); }

  function statusBadge(status) {
    if (!status || status === "OK") return "";
    if (status === "CHANGED") return '<span class="badge changed">Changed</span>';
    if (status === "NEW") return '<span class="badge new">New</span>';
    if (status === "DELETED") return '<span class="badge deleted">Deleted</span>';
    if (status === "UNMONITORED") return '<span class="badge unmonitored">No longer monitored</span>';
    return '<span class="badge error">' + esc(status) + "</span>";
  }

  var toastTimer;
  function toast(msg) {
    var el = $("toast");
    el.textContent = msg;
    el.classList.add("show");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(function () { el.classList.remove("show"); }, 2600);
  }

  /* ---------------- API ---------------- */
  // Every call is same-origin with the session cookie; changes also send the CSRF token.
  async function request(method, path, body) {
    var headers = {};
    if (body !== undefined) headers["Content-Type"] = "application/json";
    if (method !== "GET") headers["X-CSRF-TOKEN"] = state.csrf;
    var r = await fetch("api/v1/" + path, {
      method: method, credentials: "same-origin", headers: headers,
      body: body === undefined ? undefined : JSON.stringify(body)
    });
    if (r.status === 401) {
      window.location.replace("index.html");
      throw new Error("Signed out");
    }
    if (!r.ok) {
      var p = await r.json().catch(function () { return {}; });
      throw new Error(p.detail || p.title || ("Request failed (" + r.status + ")"));
    }
    return r;
  }
  async function api(method, path, body) {
    var r = await request(method, path, body);
    return r.status === 204 ? null : r.json();
  }
  async function download(method, path, body, fallbackName) {
    var r = await request(method, path, body);
    var m = /filename="?([^";]+)"?/.exec(r.headers.get("Content-Disposition") || "");
    var blob = await r.blob();
    var a = document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = m ? m[1] : fallbackName;
    document.body.appendChild(a);
    a.click();
    setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
    return a.download;
  }
  function fail(e) { if (e && e.message !== "Signed out") toast(e.message); }

  /* ---------------- Modals ---------------- */
  var lastFocus = null;
  function openModal(id) {
    lastFocus = document.activeElement;
    $(id).hidden = false;
    var first = $(id).querySelector("input, select, textarea, button");
    if (first) first.focus();
  }
  function closeModal(el) {
    el.hidden = true;
    if (lastFocus) lastFocus.focus();
  }
  Array.prototype.forEach.call(document.querySelectorAll(".modal-backdrop"), function (bd) {
    bd.addEventListener("click", function (e) { if (e.target === bd || e.target.hasAttribute("data-close")) closeModal(bd); });
  });
  document.addEventListener("keydown", function (e) {
    if (e.key !== "Escape") return;
    Array.prototype.forEach.call(document.querySelectorAll(".modal-backdrop:not([hidden])"), closeModal);
    $("alerts-panel").hidden = true;
  });

  /* ---------------- Tabs ---------------- */
  var tabs = Array.prototype.slice.call(document.querySelectorAll(".tab"));
  function selectTab(tab) {
    tabs.forEach(function (t) {
      var on = t === tab;
      t.setAttribute("aria-selected", on ? "true" : "false");
      t.tabIndex = on ? 0 : -1;
      $(t.getAttribute("aria-controls")).hidden = !on;
    });
    if (tab.id === "tab-trends") loadChart();
  }
  tabs.forEach(function (t, i) {
    t.addEventListener("click", function () { selectTab(t); });
    t.addEventListener("keydown", function (e) {
      var j = null;
      if (e.key === "ArrowRight") j = (i + 1) % tabs.length;
      if (e.key === "ArrowLeft") j = (i - 1 + tabs.length) % tabs.length;
      if (j !== null) { tabs[j].focus(); selectTab(tabs[j]); }
    });
  });

  /* ---------------- Clients ---------------- */
  async function loadClients() {
    var data = await api("GET", "portal/clients?pageSize=1000");
    state.clients = data.items;
    fillClientSelect($("imports-client"), true);
    fillClientSelect($("tree-client"), false);
    fillClientSelect($("chart-client"), true);
  }
  function fillClientSelect(sel, includeAll) {
    var current = sel.value;
    var html = includeAll ? '<option value="all">All clients</option>' : "";
    state.clients.forEach(function (c) {
      html += '<option value="' + esc(c.clientId) + '">' + esc(c.displayName) + " (" + esc(c.clientId) + ")" +
        (c.status !== "active" ? " - " + esc(c.status) : "") + "</option>";
    });
    if (!includeAll && !state.clients.length) html = '<option value="">No clients yet</option>';
    sel.innerHTML = html;
    if (current && sel.querySelector('option[value="' + current.replace(/"/g, "") + '"]')) sel.value = current;
  }

  /* ---------------- Report (kept for this browser tab only) ---------------- */
  var report = [];
  try { report = JSON.parse(sessionStorage.getItem("fg-report") || "[]"); } catch (e) { report = []; }
  function saveReport() { try { sessionStorage.setItem("fg-report", JSON.stringify(report)); } catch (e) { /* ignore */ } }

  // Items are what the server re-queries at export time (docs/api-contract.md, reports/export)
  function addToReport(kind, title, item) {
    if (report.length >= 50) { toast("A report can hold 50 items"); return; }
    report.push({ kind: kind, title: title, item: item, added: Math.floor(Date.now() / 1000) });
    saveReport();
    renderReport();
    toast("Added to report: " + title);
  }
  function renderReport() {
    $("report-count").textContent = report.length;
    $("report-export").disabled = report.length === 0;
    $("report-clear").disabled = report.length === 0;
    var list = $("report-list");
    if (!report.length) {
      list.innerHTML = '<div class="report-item"><span class="when" style="margin:0">Nothing added yet. Use the "+ Add" buttons on each tab.</span></div>';
      return;
    }
    list.innerHTML = report.map(function (r, i) {
      return '<div class="report-item"><span class="kind">' + esc(r.kind) + "</span><span>" + esc(r.title) +
        '</span><span class="when">' + fmtShort(r.added) + '</span><button class="btn ghost" data-remove="' + i + '">Remove</button></div>';
    }).join("");
  }
  $("report-list").addEventListener("click", function (e) {
    var i = e.target.getAttribute("data-remove");
    if (i === null) return;
    report.splice(+i, 1);
    saveReport();
    renderReport();
  });
  $("report-toggle").addEventListener("click", function () {
    var list = $("report-list");
    list.hidden = !list.hidden;
    this.setAttribute("aria-expanded", String(!list.hidden));
    this.textContent = list.hidden ? "Show items" : "Hide items";
  });
  $("report-clear").addEventListener("click", function () {
    report = [];
    saveReport();
    renderReport();
    toast("Report cleared");
  });
  $("report-export").addEventListener("click", async function () {
    var btn = this;
    btn.disabled = true;
    try {
      var name = await download("POST", "portal/reports/export", {
        title: "FileGuard report",
        items: report.map(function (r) { return r.item; }),
        timeZone: state.tz,
        utcOffsetMinutes: -new Date().getTimezoneOffset()
      }, "fileguard-report.html");
      $("export-text").textContent = report.length + (report.length === 1 ? " item" : " items") + " saved as " + name + ". Open it in a browser to view or print to PDF.";
      openModal("export-modal");
    } catch (e) { fail(e); } finally { btn.disabled = report.length === 0; }
  });

  /* ---------------- Tab 1: Scan imports ---------------- */
  var importsSel = $("imports-client");
  var imports = { page: 1, items: [], total: 0 };

  async function loadImports(reset) {
    if (reset) { imports.page = 1; imports.items = []; }
    var id = importsSel.value;
    try {
      var data = await api("GET", "portal/scans?page=" + imports.page + "&pageSize=50" + (id && id !== "all" ? "&clientId=" + enc(id) : ""));
      imports.items = imports.items.concat(data.items);
      imports.total = data.totalCount;
      renderImports();
    } catch (e) { fail(e); }
  }
  function numCell(n, kind) {
    if (!n) return '<td class="num"><span class="badge zero">0</span></td>';
    return '<td class="num"><span class="badge ' + kind + '">' + n + "</span></td>";
  }
  function renderImports() {
    var rows = imports.items;
    var latest = {};
    rows.forEach(function (s) { if (!latest[s.clientId]) latest[s.clientId] = s; });
    var tot = { found: 0, hashed: 0, failed: 0 };
    Object.keys(latest).forEach(function (k) {
      tot.found += latest[k].filesFound; tot.hashed += latest[k].hashed; tot.failed += latest[k].errors;
    });
    var changedAll = rows.reduce(function (a, s) { return a + s.changed; }, 0);
    $("imports-stats").innerHTML =
      '<div class="card stat"><div class="label">Files found</div><div class="value">' + tot.found + '</div><div class="hint">latest scan per client</div></div>' +
      '<div class="card stat alt"><div class="label">Files hashed</div><div class="value">' + tot.hashed + '</div><div class="hint">latest scan per client</div></div>' +
      '<div class="card stat bad"><div class="label">Failed hashes</div><div class="value">' + tot.failed + '</div><div class="hint">latest scan per client</div></div>' +
      '<div class="card stat"><div class="label">Hash changes</div><div class="value">' + changedAll + '</div><div class="hint">across ' + rows.length + " scans shown</div></div>";

    var body = $("imports-table").querySelector("tbody");
    if (!rows.length) {
      body.innerHTML = '<tr><td colspan="12" class="empty">No scans uploaded yet. Deploy an agent and start it to see uploads here.</td></tr>';
    } else {
      body.innerHTML = rows.map(function (s, i) {
        return '<tr class="scan-row" data-i="' + i + '" tabindex="0" aria-expanded="false">' +
          '<td><span class="caret">&#9656;</span></td>' +
          "<td><strong>" + esc(s.displayName) + '</strong><br><span class="mono" style="font-size:12px;color:var(--muted)">' + esc(s.clientId) + "</span></td>" +
          "<td>" + fmtDate(s.scanStartedAt) + "</td><td>" + fmtDuration(s.durationSeconds) + "</td>" +
          '<td class="num">' + s.foldersScanned + '</td><td class="num">' + s.filesFound + '</td><td class="num">' + s.hashed + "</td>" +
          numCell(s.errors, "error") + numCell(s.new, "new") + numCell(s.changed, "changed") + numCell(s.deleted, "deleted") +
          numCell(s.unmonitored, "unmonitored") + "</tr>" +
          '<tr class="detail-row" hidden><td colspan="12"></td></tr>';
      }).join("");
    }
    $("imports-more").hidden = imports.items.length >= imports.total;
  }
  async function toggleScanRow(tr) {
    var open = !tr.classList.contains("open");
    tr.classList.toggle("open", open);
    tr.setAttribute("aria-expanded", String(open));
    var detail = tr.nextElementSibling;
    detail.hidden = !open;
    if (!open || detail.getAttribute("data-loaded")) return;
    var s = imports.items[+tr.getAttribute("data-i")];
    var cell = detail.firstElementChild;
    cell.innerHTML = '<span class="muted">Loading failures...</span>';
    try {
      var data = await api("GET", "portal/clients/" + enc(s.clientId) + "/scans/" + s.scanId + "/changes?type=ERROR&pageSize=1000");
      var fails = data.items.map(function (f) {
        var since = f.ongoing ? ' <span class="muted">(since scan #' + f.firstScanId + ", " + f.seenCount + " scans)</span>" : "";
        return '<div><span class="badge error">' + esc(f.newHash) + '</span> <span class="mono">' + esc(f.filePath) + "</span>" + since + "</div>";
      }).join("") || '<span class="badge ok">No failures</span>';
      cell.innerHTML = "<strong>Scan #" + s.scanId + " failures</strong>" + fails;
      detail.setAttribute("data-loaded", "1");
    } catch (e) { cell.textContent = e.message; }
  }
  $("imports-table").addEventListener("click", function (e) {
    var tr = e.target.closest("tr.scan-row");
    if (tr) toggleScanRow(tr);
  });
  $("imports-table").addEventListener("keydown", function (e) {
    var tr = e.target.closest("tr.scan-row");
    if (tr && (e.key === "Enter" || e.key === " ")) { e.preventDefault(); toggleScanRow(tr); }
  });
  importsSel.addEventListener("change", function () { loadImports(true); });
  $("imports-refresh").addEventListener("click", function () { loadImports(true); refreshAlerts(); });
  $("imports-more").addEventListener("click", function () { imports.page++; loadImports(false); });
  $("imports-add").addEventListener("click", function () {
    var id = importsSel.value;
    addToReport("Scans", "Scan imports: " + importsSel.options[importsSel.selectedIndex].text,
      { type: "scanTable", clientId: id === "all" ? null : id });
  });

  /* ---------------- Tab 2: Client file tree (loaded one level at a time) ---------------- */
  var treeSel = $("tree-client");
  var nodeIndex = [];
  var selectedNode = null;

  var ICON_DIR = '<svg class="ico ico-dir" viewBox="0 0 24 24" fill="currentColor"><path d="M3 6a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg>';
  var ICON_FILE = '<svg class="ico ico-file" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><path d="M6 3h8l4 4v14H6z"/><path d="M14 3v4h4"/></svg>';
  var ICON_PC = '<svg class="ico ico-pc" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"><rect x="3" y="4" width="18" height="12" rx="1.5"/><path d="M8 20h8M12 16v4"/></svg>';

  function folderBadge(f) {
    if (f.error) return '<span class="badge error">' + esc(f.error) + "</span>";
    return f.needsAttention ? '<span class="badge changed">Attention</span>' : "";
  }
  function nodeHtml(n) {
    var i = nodeIndex.push(n) - 1;
    var isDir = n.kind === "folder";
    var row = '<div class="tree-row" role="treeitem" tabindex="-1" data-i="' + i + '">' +
      '<span class="twisty">' + (isDir ? "&#9656;" : "") + "</span>" +
      (isDir ? ICON_DIR : ICON_FILE) + '<span class="nm" title="' + esc(n.data.path) + '">' + esc(n.data.name) + "</span>" +
      (isDir ? folderBadge(n.data) : statusBadge(n.data.status)) + "</div>";
    return "<li" + (isDir ? ' aria-expanded="false"' : "") + ">" + row + (isDir ? '<ul role="group"></ul>' : "") + "</li>";
  }
  async function renderTree() {
    nodeIndex = [];
    selectedNode = null;
    $("tree-expand").textContent = "Expand all";
    var id = treeSel.value;
    if (!id) {
      $("tree").innerHTML = '<li class="empty">No clients yet.</li>';
      $("tree-detail").innerHTML = '<p class="empty">Deploy an agent to get started.</p>';
      return;
    }
    var c = clientById(id);
    var root = { kind: "client", client: c, data: { path: id, name: c.displayName }, loaded: false, children: [] };
    var ri = nodeIndex.push(root) - 1;
    $("tree").innerHTML = '<li aria-expanded="true"><div class="tree-row tree-root-row" role="treeitem" tabindex="0" data-i="' + ri + '">' +
      '<span class="twisty">&#9662;</span>' + ICON_PC + '<span class="nm">' + esc(c.displayName) + '</span></div><ul role="group"></ul></li>';
    var rootLi = $("tree").firstElementChild;
    selectRow(rootLi.firstElementChild);
    await loadChildren(root, rootLi);
  }
  async function loadChildren(node, li) {
    if (node.loaded) return;
    node.loaded = true;
    var ul = li.querySelector(":scope > ul");
    ul.innerHTML = '<li class="muted" style="padding:4px 12px">Loading...</li>';
    try {
      var clientId = treeSel.value;
      var level = await api("GET", "portal/clients/" + enc(clientId) + "/tree" + (node.kind === "client" ? "" : "?path=" + enc(node.data.path)));
      node.children = level.folders.map(function (f) { return { kind: "folder", data: f, loaded: false, children: [] }; })
        .concat(level.files.map(function (f) { return { kind: "file", data: f }; }));
      ul.innerHTML = node.children.map(nodeHtml).join("") ||
        '<li class="muted" style="padding:4px 12px">' + (node.kind === "client" ? "No monitored folders reported yet." : "Empty") + "</li>";
      updateTwisties();
      if (selectedNode === node) renderDetail(node);
    } catch (e) { node.loaded = false; ul.innerHTML = ""; fail(e); }
  }
  function updateTwisties() {
    Array.prototype.forEach.call($("tree").querySelectorAll("li[aria-expanded]"), function (li) {
      var tw = li.querySelector(":scope > .tree-row .twisty");
      if (tw) tw.innerHTML = li.getAttribute("aria-expanded") === "true" ? "&#9662;" : "&#9656;";
    });
  }
  function selectRow(row) {
    Array.prototype.forEach.call($("tree").querySelectorAll(".tree-row"), function (r) {
      r.classList.remove("selected"); r.tabIndex = -1; r.removeAttribute("aria-selected");
    });
    row.classList.add("selected");
    row.tabIndex = 0;
    row.setAttribute("aria-selected", "true");
    selectedNode = nodeIndex[+row.getAttribute("data-i")];
    renderDetail(selectedNode);
  }
  function toggleRow(row, force) {
    var li = row.parentElement;
    if (!li.hasAttribute("aria-expanded")) return;
    var open = force !== undefined ? force : li.getAttribute("aria-expanded") !== "true";
    li.setAttribute("aria-expanded", String(open));
    updateTwisties();
    if (open) loadChildren(nodeIndex[+row.getAttribute("data-i")], li);
  }
  $("tree").addEventListener("click", function (e) {
    var row = e.target.closest(".tree-row");
    if (!row) return;
    if (e.target.closest(".twisty") || row.classList.contains("selected")) toggleRow(row);
    else { selectRow(row); toggleRow(row, true); }
  });
  $("tree").addEventListener("keydown", function (e) {
    var row = e.target.closest(".tree-row");
    if (!row) return;
    var visible = Array.prototype.filter.call($("tree").querySelectorAll(".tree-row"), function (r) { return r.offsetParent !== null; });
    var idx = visible.indexOf(row);
    var next = null;
    if (e.key === "ArrowDown") next = visible[idx + 1];
    else if (e.key === "ArrowUp") next = visible[idx - 1];
    else if (e.key === "ArrowRight") toggleRow(row, true);
    else if (e.key === "ArrowLeft") toggleRow(row, false);
    else if (e.key === "Enter" || e.key === " ") toggleRow(row);
    else return;
    e.preventDefault();
    if (next) { selectRow(next); next.focus(); }
  });
  // Expand all loads folders level by level (capped, so a huge tree can't flood the server)
  $("tree-expand").addEventListener("click", async function () {
    var btn = this;
    var lis = $("tree").querySelectorAll("li[aria-expanded]");
    var anyClosed = Array.prototype.some.call(lis, function (li) { return li.getAttribute("aria-expanded") === "false"; });
    if (!anyClosed) {
      Array.prototype.forEach.call(lis, function (li) { li.setAttribute("aria-expanded", "false"); });
      $("tree").firstElementChild.setAttribute("aria-expanded", "true");
      btn.textContent = "Expand all";
      updateTwisties();
      return;
    }
    btn.disabled = true;
    var budget = 200;
    for (var pass = 0; pass < 50 && budget > 0; pass++) {
      var closed = Array.prototype.filter.call($("tree").querySelectorAll("li[aria-expanded='false']"), function () { return true; });
      if (!closed.length) break;
      for (var i = 0; i < closed.length && budget > 0; i++, budget--) {
        closed[i].setAttribute("aria-expanded", "true");
        await loadChildren(nodeIndex[+closed[i].firstElementChild.getAttribute("data-i")], closed[i]);
      }
    }
    updateTwisties();
    btn.disabled = false;
    btn.textContent = "Collapse all";
  });
  treeSel.addEventListener("change", renderTree);

  function prop(name, value, cls) { return "<dt>" + esc(name) + "</dt><dd" + (cls ? ' class="' + cls + '"' : "") + ">" + value + "</dd>"; }

  async function renderDetail(n) {
    var box = $("tree-detail");
    try {
      if (n.kind === "client") box.innerHTML = await clientDetailHtml(n.client.clientId);
      else if (n.kind === "folder") box.innerHTML = folderDetailHtml(n);
      else box.innerHTML = await fileDetailHtml(n.data.path);
    } catch (e) { box.innerHTML = '<p class="empty">' + esc(e.message) + "</p>"; }
  }

  async function clientDetailHtml(id) {
    var c = await api("GET", "portal/clients/" + enc(id));
    var last = c.latestScan;
    var actions = state.role === "admin"
      ? '<div class="detail-actions">' +
        (c.status !== "revoked" ? '<button class="btn secondary" data-action="enroll">New config</button>' : "") +
        '<button class="btn secondary" data-action="edit">Edit name / notes</button>' +
        (c.status !== "revoked" ? '<button class="btn ghost" data-action="revoke">Revoke</button>' : "") + "</div>"
      : "";
    var statusInfo = c.status === "pending"
      ? '<div class="callout info"><strong>Pending.</strong> The config was issued but the client hasn\'t enrolled yet.</div>'
      : c.status === "revoked" ? '<div class="callout bad"><strong>Revoked.</strong> Uploads from this client are rejected. Its history is kept.</div>' : "";
    return "<h3>" + ICON_PC.replace('class="ico ico-pc"', 'class="ico ico-pc" style="vertical-align:-3px"') + " " + esc(c.displayName) + "</h3>" + statusInfo + actions +
      '<dl class="props">' +
      prop("Client ID", esc(c.clientId), "mono") +
      prop("Status", esc(c.status)) +
      (c.notes ? prop("Notes", esc(c.notes)) : "") +
      prop("Hostname", esc(c.hostname || "Not reported yet")) +
      prop("Operating system", esc(c.os || "Not reported yet")) +
      prop("Client version", esc(c.clientVersion || "")) +
      prop("Monitored roots", c.directories.length ? c.directories.map(esc).join("<br>") : "Not reported yet", "mono") +
      prop("Scan interval", c.scanIntervalMinutes ? "Every " + c.scanIntervalMinutes + " minutes" : "") +
      prop("Enrolled", fmtDate(c.enrolledAt)) +
      prop("Last upload", fmtDate(c.lastUploadAt)) +
      prop("Current files", c.currentFileCount) +
      prop("Last scan", last ? "#" + last.scanId + ": " + last.filesFound + " found, " + last.hashed + " hashed, " + last.errors + " failed" : "No scans yet") +
      "</dl>";
  }

  function folderDetailHtml(n) {
    var f = n.data;
    var out = "<h3>" + ICON_DIR.replace('class="ico ico-dir"', 'class="ico ico-dir" style="vertical-align:-3px"') + " " + esc(f.name) + "</h3>";
    if (f.error) out += '<div class="callout bad"><strong>' + esc(f.error) + ":</strong> " + esc(ERROR_TEXT[f.error] || "") + "</div>";
    out += '<dl class="props">' +
      prop("Path", esc(f.path), "mono") +
      prop("Subfolders", f.folderCount) +
      prop("Files (all levels)", f.fileCount) +
      prop("Needs attention", f.needsAttention ? '<span class="badge changed">Yes</span>' : '<span class="badge ok">No</span>') +
      "</dl>";
    if (!n.loaded) return out + '<p class="muted">Expand the folder to list its contents.</p>';
    if (n.children.length) {
      out += '<table><thead><tr><th>Name</th><th class="num">Size</th><th>Status</th></tr></thead><tbody>' +
        n.children.map(function (k) {
          var badge = k.kind === "folder" ? (folderBadge(k.data) || '<span class="badge ok">OK</span>') : (statusBadge(k.data.status) || '<span class="badge ok">OK</span>');
          return "<tr><td>" + esc(k.data.name) + (k.kind === "folder" ? "/" : "") + '</td><td class="num">' +
            (k.kind === "file" ? fmtSize(k.data.fileSize) : "") + "</td><td>" + badge + "</td></tr>";
        }).join("") + "</tbody></table>";
    }
    return out;
  }

  async function fileDetailHtml(path) {
    var f = await api("GET", "portal/clients/" + enc(treeSel.value) + "/file?path=" + enc(path));
    var out = "<h3>" + ICON_FILE.replace('class="ico ico-file"', 'class="ico ico-file" style="vertical-align:-3px"') + " " + esc(f.name) + "</h3>";
    if (f.status === "CHANGED") out += '<div class="callout warn"><strong>Hash changed.</strong> The file content is different from an earlier scan. Confirm the change was expected.</div>';
    if (f.status === "NEW") out += '<div class="callout warn"><strong>New file.</strong> First seen in the latest scan.</div>';
    if (f.status === "DELETED") out += '<div class="callout info"><strong>Deleted.</strong> Missing from the latest scan. Its last known hash is kept below.</div>';
    if (f.status === "UNMONITORED") out += '<div class="callout info"><strong>No longer monitored.</strong> Its folder was removed from the client\'s config.</div>';
    if (ERROR_TEXT[f.status]) out += '<div class="callout bad"><strong>' + esc(f.status) + ":</strong> " + esc(ERROR_TEXT[f.status] || "") + "</div>";
    out += '<dl class="props">' +
      prop("Name", esc(f.name)) +
      prop("Path", esc(f.path), "mono") +
      prop("Size", fmtSize(f.fileSize)) +
      prop("Current SHA-256", f.currentHash ? esc(f.currentHash) : '<span class="muted">None</span>', "hash") +
      prop("Date found", fmtDate(f.firstSeen)) +
      prop("Last hash change", f.lastChanged && f.lastChanged !== f.firstSeen ? fmtDate(f.lastChanged) : "No change since first found") +
      prop("Last checked", fmtDate(f.lastChecked)) +
      "</dl>";
    out += '<div class="pane-title" style="padding-left:0">History (newest first)</div>' +
      '<table><thead><tr><th>Hash or error code</th><th>Scan</th><th>Event</th></tr></thead><tbody>' +
      f.history.slice().reverse().map(function (h) {
        var hash = isErrorCode(h.hash) ? '<span class="badge error">' + esc(h.hash) + "</span>" : esc(h.hash);
        var event = h.changeType === "ERROR"
          ? '<span class="badge error">Error</span>' + (h.seenCount > 1 ? ' <span class="muted">' + h.seenCount + " scans, until " + fmtDate(h.lastSeenAt) + "</span>" : "")
          : h.active ? '<span class="badge ok">Active</span>'
          : h.changeType === "DELETED" ? '<span class="badge deleted">Deleted</span>'
          : h.changeType === "UNMONITORED" ? '<span class="badge unmonitored">No longer monitored</span>'
          : '<span class="badge deleted">Superseded</span>';
        return '<tr><td class="hash">' + hash + "</td><td>" + fmtDate(h.scanStartedAt) + "</td><td>" + event + "</td></tr>";
      }).join("") + "</tbody></table>";
    return out;
  }

  // Admin actions on the selected client
  $("tree-detail").addEventListener("click", async function (e) {
    var action = e.target.getAttribute && e.target.getAttribute("data-action");
    if (!action || !selectedNode || selectedNode.kind !== "client") return;
    var c = selectedNode.client;
    try {
      if (action === "enroll") {
        if (!confirm("Issue a new config for " + c.displayName + "? Its current key keeps working until the new config is used.")) return;
        await download("POST", "portal/clients/" + enc(c.clientId) + "/enrollment", undefined, "client-config.json");
        toast("New config downloaded. The token inside works once, within 24 hours.");
      } else if (action === "revoke") {
        if (!confirm("Revoke " + c.displayName + "? Its uploads will be rejected. Its history is kept.")) return;
        await api("POST", "portal/clients/" + enc(c.clientId) + "/revoke");
        toast("Client revoked");
      } else if (action === "edit") {
        var name = prompt("Display name", c.displayName);
        if (name === null) return;
        var notes = prompt("Notes", c.notes || "");
        if (notes === null) return;
        await api("PATCH", "portal/clients/" + enc(c.clientId), { displayName: name, notes: notes });
        toast("Client updated");
      }
      await loadClients();
      selectedNode.client = clientById(c.clientId) || c;
      renderDetail(selectedNode);
    } catch (err) { fail(err); }
  });

  $("tree-add").addEventListener("click", function () {
    if (!selectedNode) return;
    var c = clientById(treeSel.value);
    if (selectedNode.kind === "client") addToReport("Client", c.displayName + ": client details", { type: "clientDetails", clientId: c.clientId });
    else addToReport(selectedNode.kind === "file" ? "File" : "Folder", c.displayName + ": " + selectedNode.data.path,
      { type: selectedNode.kind, clientId: c.clientId, path: selectedNode.data.path });
  });

  /* ---------------- Tab 3: Trend chart (plain SVG, no library) ---------------- */
  var chartClient = $("chart-client");
  var chartMetric = $("chart-metric");
  var chartSeries = [];
  var tip = document.createElement("div");
  tip.className = "chart-tip";
  tip.hidden = true;
  document.body.appendChild(tip);

  function seriesColors() { return [cssVar("--orange"), cssVar("--aubergine"), "#2E7D32", "#1565C0", "#B45309", "#6A1B9A"]; }
  function niceMax(v) {
    if (v <= 5) return 5;
    var p = Math.pow(10, Math.floor(Math.log10(v)));
    var steps = [1, 2, 2.5, 5, 10];
    for (var i = 0; i < steps.length; i++) if (steps[i] * p >= v) return steps[i] * p;
    return 10 * p;
  }
  async function loadChart() {
    try {
      var id = chartClient.value;
      var data = await api("GET", "portal/trends?measure=" + enc(chartMetric.value) + (id && id !== "all" ? "&clientId=" + enc(id) : ""));
      chartSeries = data.series;
      renderChart();
    } catch (e) { fail(e); }
  }
  function renderChart() {
    var colors = seriesColors();
    var label = chartMetric.options[chartMetric.selectedIndex].text;
    var series = chartSeries.filter(function (s) { return s.points.length; });
    $("chart-legend").innerHTML = series.map(function (s, k) {
      return '<span><i style="background:' + colors[k % colors.length] + '"></i>' + esc(s.displayName) + "</span>";
    }).join("");
    if (!series.length) { $("chart").innerHTML = '<p class="empty">No scans to chart yet.</p>'; return; }

    var W = 760, H = 340, m = { t: 20, r: 24, b: 56, l: 48 };
    var iw = W - m.l - m.r, ih = H - m.t - m.b;
    var n = Math.max.apply(null, series.map(function (s) { return s.points.length; }));
    var maxV = 0;
    series.forEach(function (s) { s.points.forEach(function (p) { maxV = Math.max(maxV, p.value); }); });
    var yMax = niceMax(Math.max(maxV, 1));
    var ticks = yMax <= 5 ? yMax : 5;
    function x(i) { return m.l + (n === 1 ? iw / 2 : (i * iw) / (n - 1)); }
    function y(v) { return m.t + ih - (v / yMax) * ih; }

    var svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ' + W + " " + H + '" role="img" aria-label="' + esc(label) + '" font-family="Ubuntu, Segoe UI, sans-serif">';
    for (var k = 0; k <= ticks; k++) {
      var v = (yMax / ticks) * k, yy = y(v);
      svg += '<line x1="' + m.l + '" x2="' + (W - m.r) + '" y1="' + yy + '" y2="' + yy + '" stroke="' + (k === 0 ? "#AEA79F" : "#ECE8E5") + '" stroke-width="1"/>';
      svg += '<text x="' + (m.l - 8) + '" y="' + (yy + 4) + '" text-anchor="end" font-size="12" fill="#6A6460">' + (Math.round(v * 10) / 10) + "</text>";
    }
    var step = Math.max(1, Math.ceil(n / 12));
    for (var i = 0; i < n; i += step) {
      svg += '<text x="' + x(i) + '" y="' + (H - m.b + 18) + '" text-anchor="middle" font-size="11" fill="#6A6460">Scan ' + (i + 1) + "</text>";
      if (series.length === 1) svg += '<text x="' + x(i) + '" y="' + (H - m.b + 32) + '" text-anchor="middle" font-size="10" fill="#9A938E">' + fmtShort(series[0].points[i].scanStartedAt) + "</text>";
    }
    svg += '<text x="' + (m.l + iw / 2) + '" y="' + (H - 6) + '" text-anchor="middle" font-size="12" fill="' + cssVar("--aubergine-mid") + '">Scan (oldest to newest)</text>';
    series.forEach(function (s, si) {
      var color = colors[si % colors.length];
      svg += '<polyline points="' + s.points.map(function (p, j) { return x(j) + "," + y(p.value); }).join(" ") +
        '" fill="none" stroke="' + color + '" stroke-width="2.5" stroke-linejoin="round" stroke-linecap="round"/>';
      s.points.forEach(function (p, j) {
        svg += '<circle cx="' + x(j) + '" cy="' + y(p.value) + '" r="4.5" fill="#fff" stroke="' + color + '" stroke-width="2.5" ' +
          'data-tip="' + esc(s.displayName + " · Scan #" + p.scanId + " · " + fmtDate(p.scanStartedAt) + " · " + p.value) + '"/>';
      });
    });
    $("chart").innerHTML = svg + "</svg>";
  }
  $("chart").addEventListener("mousemove", function (e) {
    var t = e.target.getAttribute && e.target.getAttribute("data-tip");
    if (!t) { tip.hidden = true; return; }
    tip.textContent = t;
    tip.hidden = false;
    tip.style.left = Math.min(e.clientX + 12, window.innerWidth - tip.offsetWidth - 8) + "px";
    tip.style.top = (e.clientY - 34) + "px";
  });
  $("chart").addEventListener("mouseleave", function () { tip.hidden = true; });
  chartMetric.addEventListener("change", loadChart);
  chartClient.addEventListener("change", loadChart);
  $("chart-add").addEventListener("click", function () {
    var id = chartClient.value;
    addToReport("Chart", chartMetric.options[chartMetric.selectedIndex].text + " (" + chartClient.options[chartClient.selectedIndex].text + ")",
      { type: "trend", measure: chartMetric.value, clientId: id === "all" ? null : id });
  });

  /* ---------------- Alerts ---------------- */
  var alertItems = [];
  async function refreshAlerts() {
    try {
      var data = await api("GET", "portal/alerts?pageSize=50");
      alertItems = data.items;
      $("alerts-count").textContent = data.totalCount;
      renderAlerts();
    } catch (e) { fail(e); }
  }
  function renderAlerts() {
    $("alerts-list").innerHTML = alertItems.map(function (a) {
      return '<div class="alert-item"><strong>' + esc(a.displayName) + "</strong>: " + esc(a.message) +
        '<div class="when">' + (a.count > 1 ? a.count + " times, last " : "") + fmtDate(a.lastAt) + "</div>" +
        (state.role === "admin" ? '<button class="btn ghost" data-ack="' + a.alertId + '">Acknowledge</button>' : "") + "</div>";
    }).join("") || '<div class="alert-item muted">No open alerts.</div>';
  }
  $("alerts-open").addEventListener("click", function () {
    var panel = $("alerts-panel");
    panel.hidden = !panel.hidden;
    this.setAttribute("aria-expanded", String(!panel.hidden));
    if (!panel.hidden) refreshAlerts();
  });
  $("alerts-list").addEventListener("click", async function (e) {
    var id = e.target.getAttribute && e.target.getAttribute("data-ack");
    if (!id) return;
    try { await api("POST", "portal/alerts/" + id + "/acknowledge"); toast("Alert acknowledged"); refreshAlerts(); } catch (err) { fail(err); }
  });

  /* ---------------- Deploy new agent (admins) ---------------- */
  $("deploy-open").addEventListener("click", function () {
    $("deploy-form").reset();
    $("deploy-error").textContent = "";
    openModal("deploy-modal");
  });
  $("deploy-form").addEventListener("submit", async function (e) {
    e.preventDefault();
    var f = e.target;
    var body = {
      displayName: f.displayName.value.trim(),
      directories: f.directories.value.split(/\r?\n/).map(function (s) { return s.trim(); }).filter(Boolean),
      notes: f.notes.value.trim() || null
    };
    if (f.scanIntervalMinutes.value) body.scanIntervalMinutes = Number(f.scanIntervalMinutes.value);
    try {
      await download("POST", "portal/agents", body, "client-config.json");
      closeModal($("deploy-modal"));
      toast("client-config.json downloaded for " + body.displayName);
      await loadClients();
    } catch (err) { $("deploy-error").textContent = err.message; }
  });

  /* ---------------- Users (admins) ---------------- */
  async function loadUsers() {
    try {
      var users = await api("GET", "portal/users");
      $("users-table").querySelector("tbody").innerHTML = users.map(function (u) {
        var me = u.username === state.username;
        return "<tr><td>" + esc(u.username) + (me ? ' <span class="muted">(you)</span>' : "") + "</td><td>" + esc(u.role) + "</td><td>" +
          (u.disabled ? '<span class="badge deleted">Disabled</span>' : '<span class="badge ok">Active</span>') + "</td><td>" + fmtDate(u.lastLoginAt) + "</td><td>" +
          (me ? "" : '<button class="btn ghost" data-user="' + esc(u.username) + '" data-op="role">' + (u.role === "admin" ? "Make viewer" : "Make admin") + "</button> " +
            '<button class="btn ghost" data-user="' + esc(u.username) + '" data-op="disable">' + (u.disabled ? "Enable" : "Disable") + "</button> ") +
          '<button class="btn ghost" data-user="' + esc(u.username) + '" data-op="password">Reset password</button></td></tr>';
      }).join("");
      $("users-table").setAttribute("data-users", JSON.stringify(users));
    } catch (e) { $("users-error").textContent = e.message; }
  }
  $("users-open").addEventListener("click", function () {
    $("user-form").reset();
    $("users-error").textContent = "";
    openModal("users-modal");
    loadUsers();
  });
  $("users-table").addEventListener("click", async function (e) {
    var name = e.target.getAttribute && e.target.getAttribute("data-user");
    if (!name) return;
    var users = JSON.parse(this.getAttribute("data-users") || "[]");
    var u = users.filter(function (x) { return x.username === name; })[0];
    var op = e.target.getAttribute("data-op");
    var body = {};
    if (op === "role") body.role = u.role === "admin" ? "viewer" : "admin";
    if (op === "disable") body.disabled = !u.disabled;
    if (op === "password") {
      var pw = prompt("New password for " + name + " (12+ characters)");
      if (!pw) return;
      body.password = pw;
    }
    try { await api("PATCH", "portal/users/" + enc(name), body); $("users-error").textContent = ""; loadUsers(); }
    catch (err) { $("users-error").textContent = err.message; }
  });
  $("user-form").addEventListener("submit", async function (e) {
    e.preventDefault();
    var f = e.target;
    try {
      await api("POST", "portal/users", { username: f.username.value.trim(), password: f.password.value, role: f.role.value });
      f.reset();
      $("users-error").textContent = "";
      toast("User added");
      loadUsers();
    } catch (err) { $("users-error").textContent = err.message; }
  });

  /* ---------------- Time zone toggle (UTC or this computer's time zone) ---------------- */
  function applyTz() {
    Array.prototype.forEach.call(document.querySelectorAll(".tz-toggle button"), function (b) {
      b.setAttribute("aria-pressed", String(b.getAttribute("data-tz") === state.tz));
    });
  }
  document.querySelector(".tz-toggle").addEventListener("click", function (e) {
    var tz = e.target.getAttribute && e.target.getAttribute("data-tz");
    if (!tz || tz === state.tz) return;
    state.tz = tz;
    try { localStorage.setItem("fg-tz", tz); } catch (err) { /* ignore */ }
    applyTz();
    renderImports();
    renderReport();
    renderChart();
    renderAlerts();
    if (selectedNode) renderDetail(selectedNode);
  });

  /* ---------------- Sign out ---------------- */
  $("sign-out").addEventListener("click", async function () {
    try { await api("POST", "auth/logout"); } catch (e) { /* signed out anyway */ }
    window.location.replace("index.html");
  });

  /* ---------------- Easter egg: up up down down left right left right B A ---------------- */
  var konami = ["ArrowUp", "ArrowUp", "ArrowDown", "ArrowDown", "ArrowLeft", "ArrowRight", "ArrowLeft", "ArrowRight", "b", "a"];
  var konamiAt = 0;
  document.addEventListener("keydown", function (e) {
    var key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
    konamiAt = key === konami[konamiAt] ? konamiAt + 1 : (key === konami[0] ? 1 : 0);
    if (konamiAt < konami.length) return;
    konamiAt = 0;
    var on = document.documentElement.classList.toggle("gundam");
    try { localStorage.setItem("fg-theme", on ? "gundam" : ""); } catch (err) { /* ignore */ }
    toast(on ? "Mobile suit colours: launching!" : "Back to standard colours");
    renderChart();
  });

  /* ---------------- Start ---------------- */
  async function start() {
    applyTz();
    renderReport();
    try {
      var me = await api("GET", "auth/me");
      state.username = me.username;
      state.role = me.role;
      state.csrf = me.csrfToken;
      $("user-name").textContent = me.username;
      $("deploy-open").hidden = me.role !== "admin";
      $("users-open").hidden = me.role !== "admin";
      await loadClients();
      await Promise.all([loadImports(true), renderTree(), refreshAlerts()]);
      setInterval(refreshAlerts, 60000);
    } catch (e) { fail(e); }
  }
  start();
})();
