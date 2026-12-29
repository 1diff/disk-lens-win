(function () {
  "use strict";

  var PAGES = [
    { id: "overview", label: "总览" },
    { id: "directories", label: "目录分析" },
    { id: "applications", label: "应用分析" },
    { id: "system", label: "系统分析" },
    { id: "residuals", label: "疑似残留" },
    { id: "files", label: "大文件" },
    { id: "recommendations", label: "处理建议" }
  ];

  var RISK_META = {
    low: { label: "低风险", cls: "risk-low" },
    medium: { label: "中风险", cls: "risk-medium" },
    high: { label: "高风险", cls: "risk-high" },
    protected: { label: "受保护", cls: "risk-protected" },
    unknown: { label: "未知", cls: "risk-unknown" }
  };

  var RESIDUAL_META = {
    activeOrReferenced: { label: "仍在活动或引用", cls: "risk-protected" },
    insufficient: { label: "证据不足", cls: "risk-unknown" },
    high: { label: "高置信疑似残留", cls: "risk-medium" },
    medium: { label: "中置信（需核实）", cls: "risk-medium" },
    low: { label: "弱线索（默认折叠）", cls: "risk-unknown" },
    none: { label: "无产品线索", cls: "risk-unknown" }
  };

  var STATUS_LABEL = {
    completed: "完整完成",
    partial: "部分结果（存在受限或降级）",
    cancelled: "已取消（未扫描完成）",
    preflightFailed: "预检失败",
    failed: "运行失败"
  };

  // Native macOS System Settings -> Storage palette (vibrant yet refined light-mode accents).
  var STORAGE_PALETTE = [
    "#007aff", "#af52de", "#ff3b30", "#ff9500",
    "#34c759", "#00c7be", "#ffcc00", "#5856d6",
    "#ff2d55", "#64d2ff", "#a2845e", "#aeaeb2"
  ];

  function decodePayload() {
    var el = document.getElementById("windisklens-payload");
    if (!el) throw new Error("Missing report payload");
    var b64 = (el.textContent || "").trim();
    var bin = atob(b64);
    var bytes = new Uint8Array(bin.length);
    for (var i = 0; i < bin.length; i++) {
      bytes[i] = bin.charCodeAt(i);
    }
    var jsonText = new TextDecoder("utf-8").decode(bytes);
    return JSON.parse(jsonText);
  }

  function toBigInt(val) {
    if (val === null || val === undefined || val === "") return null;
    try {
      return BigInt(String(val));
    } catch (e) {
      return null;
    }
  }

  function compareByteStrDesc(a, b) {
    var ba = toBigInt(a);
    var bb = toBigInt(b);
    if (ba === null && bb === null) return 0;
    if (ba === null) return 1;
    if (bb === null) return -1;
    if (ba > bb) return -1;
    if (ba < bb) return 1;
    return 0;
  }

  function formatRawBytes(val) {
    var bi = toBigInt(val);
    if (bi === null) return "未知";
    var neg = bi < 0n;
    var s = (neg ? -bi : bi).toString().replace(/\B(?=(\d{3})+(?!\d))/g, ",");
    return (neg ? "-" : "") + s + " 字节";
  }

  function formatBytes(val) {
    var bi = toBigInt(val);
    if (bi === null) return "未知";
    var neg = bi < 0n;
    var abs = neg ? -bi : bi;
    if (abs === 0n) return "0 B";
    var units = ["B", "KiB", "MiB", "GiB", "TiB"];
    var idx = 0;
    var num = Number(abs);
    while (num >= 1024 && idx < units.length - 1) {
      num = num / 1024;
      idx++;
    }
    var text = idx === 0 ? String(abs) : num.toFixed(num >= 100 ? 1 : 2);
    return (neg ? "-" : "") + text + " " + units[idx];
  }

  function createEl(tag, cls, text) {
    var node = document.createElement(tag);
    if (cls) node.className = cls;
    if (text !== undefined && text !== null) node.textContent = String(text);
    return node;
  }

  function byteSpan(val, cls) {
    var span = createEl("span", cls || "", formatBytes(val));
    span.title = formatRawBytes(val);
    return span;
  }

  function riskPill(risk) {
    var meta = RISK_META[risk] || RISK_META.unknown;
    return createEl("span", "pill " + meta.cls, meta.label);
  }

  function showToast(msg) {
    var t = document.getElementById("toast");
    if (!t) return;
    t.textContent = msg;
    t.hidden = false;
    clearTimeout(t._timer);
    t._timer = setTimeout(function () { t.hidden = true; }, 2600);
  }

  function copyPath(path) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(path).then(function () {
        showToast("已复制路径到剪贴板");
      }).catch(function () {
        window.prompt("浏览器限制自动复制，请手动复制以下路径：", path);
      });
    } else {
      window.prompt("浏览器限制自动复制，请手动复制以下路径：", path);
    }
  }

  var state = {
    report: null,
    activePage: "overview",
    dirViewMode: "tree",       // tree | top100
    expandedDirs: {},
    expandedDetails: {},
    fileRankMode: "allocated", // allocated | logical
    fileSizeFilter: "all",     // all | 100m | 500m | 1g
    fileSearch: "",
    showLowResiduals: false
  };

  function renderNav() {
    var nav = document.getElementById("nav-list");
    nav.textContent = "";
    var r = state.report;
    var counts = {
      overview: "",
      directories: String((r.directories || []).length),
      applications: String((r.applications || []).filter(function (a) { return !a.isSpecialBucket; }).length),
      system: String((r.systemFacts || []).length),
      residuals: String((r.residuals || []).length),
      files: String((r.files || []).length),
      recommendations: String((r.recommendations || []).length)
    };

    PAGES.forEach(function (p) {
      var btn = createEl("button", "nav-btn");
      btn.type = "button";
      btn.setAttribute("role", "tab");
      btn.setAttribute("aria-selected", state.activePage === p.id ? "true" : "false");

      var left = createEl("span", "nav-btn-left", p.label);
      btn.appendChild(left);
      if (counts[p.id]) {
        btn.appendChild(createEl("span", "nav-count", counts[p.id]));
      }
      btn.addEventListener("click", function () {
        state.activePage = p.id;
        renderAll();
      });
      nav.appendChild(btn);
    });
  }

  function renderTopbar() {
    var topbar = document.getElementById("topbar");
    topbar.textContent = "";
    var r = state.report;
    var pageObj = PAGES.filter(function (p) { return p.id === state.activePage; })[0] || PAGES[0];

    topbar.appendChild(createEl("h1", "page-heading", pageObj.label));

    var strip = createEl("div", "meta-strip");
    var statusPill = createEl("span", "meta-pill status-" + r.run.status);
    statusPill.appendChild(createEl("span", "status-dot"));
    statusPill.appendChild(createEl("strong", "", STATUS_LABEL[r.run.status] || r.run.status));
    strip.appendChild(statusPill);

    var timePill = createEl("span", "meta-pill");
    timePill.appendChild(createEl("span", "", "扫描时间 "));
    timePill.appendChild(createEl("strong", "", r.run.finishedAtUtc + " (" + r.run.localOffset + ")"));
    strip.appendChild(timePill);

    var privPill = createEl("span", "meta-pill");
    privPill.appendChild(createEl("span", "", "权限 "));
    privPill.appendChild(createEl("strong", "", r.run.privilege === "elevated" ? "管理员" : (r.run.privilege === "simulated" ? "模拟环境" : "普通用户")));
    strip.appendChild(privPill);

    var scopePill = createEl("span", "meta-pill");
    scopePill.appendChild(createEl("span", "", "范围 "));
    scopePill.appendChild(createEl("strong", "", r.run.targetVolume + " · 仅元数据"));
    strip.appendChild(scopePill);

    topbar.appendChild(strip);

    var demoSlot = document.getElementById("demo-badge-slot");
    demoSlot.textContent = "";
    if (r.run.isDemo) {
      demoSlot.appendChild(createEl("div", "demo-banner", "演示数据 · 非真实磁盘扫描结果"));
    }
  }

  function renderGlobalAlerts() {
    var box = document.getElementById("global-alerts");
    box.textContent = "";
    var r = state.report;
    var warnings = [].concat(r.run.warnings || [], r.reconciliation.warnings || [], r.coverage.truncationNotes || []);
    warnings.forEach(function (w) {
      var cls = r.reconciliation.negativeDifference ? "alert-card danger" : "alert-card warn";
      box.appendChild(createEl("div", cls, w));
    });
  }

  function renderOverview(root) {
    var r = state.report;
    var rec = r.reconciliation;

    var grid = createEl("div", "kpi-grid");
    var tiles = [
      { label: "卷总容量", val: rec.capacityBytes, foot: "文件系统: " + (r.volume.fileSystem || "未知") },
      { label: "卷已用空间", val: rec.usedBytes, foot: rec.usedPercent !== null ? ("使用率 " + rec.usedPercent.toFixed(2) + "%") : "使用率未知" },
      { label: "卷总空闲 / 当前可用", val: rec.freeBytes, foot: "当前用户可用: " + formatBytes(rec.availableBytes) },
      { label: "已解释文件分配量", val: rec.accountedBytes, foot: "唯一对象 " + r.coverage.uniqueObjects + " · 共享 " + formatBytes(rec.sharedBytes) },
      { label: "尚未解释的卷差额", val: rec.differenceBytes, foot: "期间变化 " + formatBytes(rec.changeBytes) }
    ];

    tiles.forEach(function (t) {
      var tile = createEl("div", "kpi-tile");
      tile.appendChild(createEl("div", "kpi-label", t.label));
      tile.appendChild(byteSpan(t.val, "kpi-value"));
      tile.appendChild(createEl("div", "kpi-foot", t.foot));
      grid.appendChild(tile);
    });
    root.appendChild(grid);

    // macOS Storage Segmented Bar Card
    var barCard = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "存储分布总览（去重主账 + 卷差额）"));
    hdr.appendChild(createEl("span", "card-sub", "12 类互斥汇总合计严格等于已解释分配量，禁止与应用页叠加"));
    barCard.appendChild(hdr);

    var chartsDisabled = window.__WINDISKLENS_DISABLE_CHARTS__ === true || location.search.indexOf("nochart=1") >= 0;
    if (rec.negativeDifference) {
      barCard.appendChild(createEl("div", "alert-card danger", "当前对账出现负差（" + formatBytes(rec.differenceBytes) + "），按规范已禁用占比条形图，请先查看下方明细与问题记录。"));
    } else if (chartsDisabled) {
      barCard.appendChild(createEl("div", "alert-card", "图表已处于离线降级模式，以下摘要与分类表仍完整可用。"));
    } else {
      try {
        var usedBi = toBigInt(rec.usedBytes);
        if (usedBi !== null && usedBi > 0n) {
          var segments = (r.categories || [])
            .filter(function (c) { return toBigInt(c.allocatedBytes) > 0n; })
            .map(function (c) { return { name: c.code + " " + c.name, bytes: c.allocatedBytes }; });
          var diffBi = toBigInt(rec.differenceBytes);
          if (diffBi !== null && diffBi > 0n) {
            segments.push({ name: "未解释卷差额", bytes: rec.differenceBytes });
          }
          var barWrap = createEl("div", "storage-bar-wrap");
          var bar = createEl("div", "storage-bar");
          var legend = createEl("div", "storage-legend");

          segments.forEach(function (seg, idx) {
            var segBi = toBigInt(seg.bytes);
            var pct = Number(segBi * 10000n / usedBi) / 100;
            var color = STORAGE_PALETTE[idx % STORAGE_PALETTE.length];
            var piece = createEl("div", "storage-seg");
            piece.style.width = Math.max(pct, 0.8) + "%";
            piece.style.background = color;
            piece.title = seg.name + "：" + formatBytes(seg.bytes) + "（" + formatRawBytes(seg.bytes) + "，占已用 " + pct.toFixed(2) + "%）";
            bar.appendChild(piece);

            var li = createEl("span", "legend-item");
            var sw = createEl("span", "legend-swatch");
            sw.style.background = color;
            li.appendChild(sw);
            li.appendChild(createEl("span", "", seg.name + " · "));
            li.appendChild(byteSpan(seg.bytes));
            legend.appendChild(li);
          });

          barWrap.appendChild(bar);
          barWrap.appendChild(legend);
          barCard.appendChild(barWrap);
        }
      } catch (e) {
        barCard.appendChild(createEl("div", "alert-card", "图形渲染异常，已自动降级为表格展示。"));
      }
    }

    // Expandable "How calculated & blind spots"
    var calcBtn = createEl("button", "btn-ghost", state.expandedDetails.calc ? "收起口径与盲区说明" : "查看：每个数字怎么算？哪些地方没扫到？");
    calcBtn.type = "button";
    calcBtn.addEventListener("click", function () {
      state.expandedDetails.calc = !state.expandedDetails.calc;
      renderAll();
    });
    barCard.appendChild(calcBtn);

    if (state.expandedDetails.calc) {
      var panel = createEl("div", "detail-panel");
      panel.appendChild(createEl("div", "", "对账公式：卷已用量 = 卷总容量 - 卷总空闲量；卷差额 = 卷已用量 - 已解释唯一文件分配量。"));
      panel.appendChild(createEl("div", "", "覆盖统计：已枚举路径 " + r.coverage.scannedPaths + "，唯一对象 " + r.coverage.uniqueObjects + "，已扫目录 " + r.coverage.directoriesScanned + "，跳过目录 " + r.coverage.skippedDirectories + "，无法计量对象 " + r.coverage.unmeasurableObjects + "。"));
      (r.coverage.sources || []).forEach(function (src) {
        panel.appendChild(createEl("div", "", "采集源 [" + src.name + "]：" + src.status + "（范围：" + src.scope + "）" + (src.detail ? " — " + src.detail : "")));
      });
      barCard.appendChild(panel);
    }
    root.appendChild(barCard);

    // 12 Categories Table
    var catCard = createEl("div", "card");
    catCard.appendChild(createEl("h2", "card-title", "12 类空间主账明细"));
    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    ["编码", "主分类", "唯一对象数", "实际分配量", "处理边界"].forEach(function (h, i) {
      var th = createEl("th", i === 2 || i === 3 ? "num" : "", h);
      hr.appendChild(th);
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    var tbody = createEl("tbody");
    (r.categories || []).slice().sort(function (a, b) {
      var cmp = compareByteStrDesc(a.allocatedBytes, b.allocatedBytes);
      return cmp !== 0 ? cmp : a.code.localeCompare(b.code);
    }).forEach(function (c) {
      var tr = createEl("tr");
      tr.appendChild(createEl("td", "", c.code));
      tr.appendChild(createEl("td", "", c.name));
      tr.appendChild(createEl("td", "num", String(c.uniqueObjectCount)));
      var tdBytes = createEl("td", "num");
      tdBytes.appendChild(byteSpan(c.allocatedBytes));
      tr.appendChild(tdBytes);
      tr.appendChild(createEl("td", "", c.boundary));
      tbody.appendChild(tr);
    });
    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    catCard.appendChild(tw);
    root.appendChild(catCard);

    // Top 5 priority checks
    var top5Card = createEl("div", "card");
    var t5h = createEl("div", "card-header");
    t5h.appendChild(createEl("h2", "card-title", "优先检查前 5 项"));
    t5h.appendChild(createEl("span", "card-sub", "按风险从低到高排序，实际释放量需人工处理后复扫确认"));
    top5Card.appendChild(t5h);

    var top5 = (r.recommendations || []).slice(0, 5);
    if (top5.length === 0) {
      top5Card.appendChild(createEl("div", "card-sub", "本次扫描暂无可生成的优先检查项。"));
    } else {
      var tw2 = createEl("div", "table-wrap");
      var tbl2 = createEl("table");
      var th2 = createEl("thead");
      var hr2 = createEl("tr");
      ["风险", "检查项", "候选规模", "预估上限", "人工入口"].forEach(function (h, i) {
        hr2.appendChild(createEl("th", i === 2 || i === 3 ? "num" : "", h));
      });
      th2.appendChild(hr2);
      tbl2.appendChild(th2);
      var tb2 = createEl("tbody");
      top5.forEach(function (item) {
        var tr = createEl("tr");
        var tdR = createEl("td");
        tdR.appendChild(riskPill(item.risk));
        tr.appendChild(tdR);
        tr.appendChild(createEl("td", "", item.title));
        var tdC = createEl("td", "num");
        tdC.appendChild(byteSpan(item.candidateBytes));
        tr.appendChild(tdC);
        var tdU = createEl("td", "num");
        tdU.appendChild(item.upperBoundBytes === null ? createEl("span", "", "不可估算") : byteSpan(item.upperBoundBytes));
        tr.appendChild(tdU);
        tr.appendChild(createEl("td", "", item.manualStep));
        tb2.appendChild(tr);
      });
      tbl2.appendChild(tb2);
      tw2.appendChild(tbl2);
      top5Card.appendChild(tw2);
    }
    root.appendChild(top5Card);
  }

  function renderDirectories(root) {
    var r = state.report;
    var dirs = r.directories || [];
    var fileById = {};
    (r.files || []).forEach(function (f) { fileById[f.id] = f; });

    var byParent = {};
    var rootNodes = [];
    dirs.forEach(function (d) {
      if (!d.parentId) {
        rootNodes.push(d);
      } else {
        if (!byParent[d.parentId]) byParent[d.parentId] = [];
        byParent[d.parentId].push(d);
      }
    });
    Object.keys(byParent).forEach(function (k) {
      byParent[k].sort(function (a, b) {
        var cmp = compareByteStrDesc(a.exclusiveBytes, b.exclusiveBytes);
        return cmp !== 0 ? cmp : a.path.localeCompare(b.path);
      });
    });

    var card = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "目录分析（独占量 + 共享引用分离）"));
    hdr.appendChild(createEl("span", "card-sub", "共享硬链接仅在虚拟“共享对象”节点计入一次，各目录独占量不含共享文件"));
    card.appendChild(hdr);

    var bar = createEl("div", "controls-bar");
    var segMode = createEl("div", "segmented");
    [
      { id: "tree", label: "目录树下钻" },
      { id: "top100", label: "前 100 大目录" }
    ].forEach(function (m) {
      var b = createEl("button", "seg-btn" + (state.dirViewMode === m.id ? " active" : ""), m.label);
      b.type = "button";
      b.addEventListener("click", function () { state.dirViewMode = m.id; renderAll(); });
      segMode.appendChild(b);
    });
    bar.appendChild(segMode);
    card.appendChild(bar);

    function appendTopFilesDrawer(tbody, node, colSpan) {
      var topKey = "dirTop:" + node.id;
      if (!state.expandedDetails[topKey]) return;
      var ids = (Array.isArray(node.topFileIds) ? node.topFileIds : []).slice(0, 20);
      var dtr = createEl("tr");
      var dtd = createEl("td");
      dtd.colSpan = colSpan;
      var panel = createEl("div", "detail-panel");
      panel.appendChild(createEl("div", "", "目录内前 " + ids.length + " 大直属文件（最多展示 20 项）："));
      ids.forEach(function (fid) {
        var f = fileById[fid];
        if (!f) return;
        var line = createEl("div", "tree-row");
        line.style.justifyContent = "space-between";
        line.style.marginTop = "6px";
        var left = createEl("span", "path-cell", f.path);
        var right = createEl("span", "");
        right.appendChild(byteSpan(f.allocatedBytes));
        right.appendChild(createEl("span", "", " "));
        right.appendChild(riskPill(f.risk));
        line.appendChild(left);
        line.appendChild(right);
        panel.appendChild(line);
      });
      dtd.appendChild(panel);
      dtr.appendChild(dtd);
      tbody.appendChild(dtr);
    }

    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    var headers = state.dirViewMode === "top100"
      ? ["排名", "目录路径", "独占子树量", "共享引用量", "文件数", "错误数", "操作"]
      : ["目录路径", "独占子树量", "共享引用量", "文件数", "错误数", "操作"];
    headers.forEach(function (h, i) {
      var isNum = state.dirViewMode === "top100" ? (i >= 2 && i <= 5) : (i >= 1 && i <= 4);
      hr.appendChild(createEl("th", isNum ? "num" : "", h));
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    var tbody = createEl("tbody");

    function appendActionButtons(tdAct, node) {
      var topIds = (Array.isArray(node.topFileIds) ? node.topFileIds : []).filter(function (fid) { return !!fileById[fid]; });
      if (topIds.length > 0) {
        var topKey = "dirTop:" + node.id;
        var tfBtn = createEl("button", "btn-ghost", state.expandedDetails[topKey] ? "收起文件" : "前20文件 (" + Math.min(topIds.length, 20) + ")");
        tfBtn.type = "button";
        tfBtn.style.marginRight = "6px";
        tfBtn.addEventListener("click", function () {
          state.expandedDetails[topKey] = !state.expandedDetails[topKey];
          renderAll();
        });
        tdAct.appendChild(tfBtn);
      }
      if (!node.isVirtualShared) {
        var cp = createEl("button", "btn-ghost", "复制路径");
        cp.type = "button";
        cp.addEventListener("click", function () { copyPath(node.path); });
        tdAct.appendChild(cp);
      }
    }

    if (state.dirViewMode === "top100") {
      var ranked = dirs.filter(function (d) { return !d.isVirtualShared; }).slice().sort(function (a, b) {
        var cmp = compareByteStrDesc(a.exclusiveBytes, b.exclusiveBytes);
        return cmp !== 0 ? cmp : a.path.localeCompare(b.path);
      }).slice(0, 100);

      ranked.forEach(function (node, idx) {
        var tr = createEl("tr");
        tr.appendChild(createEl("td", "", "#" + (idx + 1)));
        tr.appendChild(createEl("td", "path-cell", node.path));
        var tdEx = createEl("td", "num");
        tdEx.appendChild(byteSpan(node.exclusiveBytes));
        tr.appendChild(tdEx);
        var tdSh = createEl("td", "num");
        tdSh.appendChild(byteSpan(node.sharedRefBytes));
        tr.appendChild(tdSh);
        tr.appendChild(createEl("td", "num", String(node.fileCount)));
        tr.appendChild(createEl("td", "num", String(node.errorCount)));
        var tdAct = createEl("td");
        appendActionButtons(tdAct, node);
        tr.appendChild(tdAct);
        tbody.appendChild(tr);
        appendTopFilesDrawer(tbody, node, 7);
      });
    } else {
      function appendTree(node, indent) {
        var children = byParent[node.id] || [];
        var tr = createEl("tr");
        var tdName = createEl("td");
        var row = createEl("div", "tree-row");
        row.style.paddingLeft = (indent * 18) + "px";
        if (children.length > 0) {
          var isOpen = state.expandedDirs[node.id] !== undefined ? state.expandedDirs[node.id] : (indent === 0);
          var btn = createEl("button", "tree-toggle", isOpen ? "▾" : "▸");
          btn.type = "button";
          btn.addEventListener("click", function () {
            state.expandedDirs[node.id] = !isOpen;
            renderAll();
          });
          row.appendChild(btn);
        } else {
          row.appendChild(createEl("span", "tree-toggle", "·"));
        }
        var nameSpan = createEl("span", node.isVirtualShared ? "pill risk-protected" : "", node.name);
        nameSpan.title = node.path;
        row.appendChild(nameSpan);
        tdName.appendChild(row);
        tr.appendChild(tdName);

        var tdEx = createEl("td", "num");
        tdEx.appendChild(byteSpan(node.exclusiveBytes));
        tr.appendChild(tdEx);

        var tdSh = createEl("td", "num");
        tdSh.appendChild(byteSpan(node.sharedRefBytes));
        tr.appendChild(tdSh);

        tr.appendChild(createEl("td", "num", String(node.fileCount)));
        tr.appendChild(createEl("td", "num", String(node.errorCount)));

        var tdAct = createEl("td");
        appendActionButtons(tdAct, node);
        tr.appendChild(tdAct);
        tbody.appendChild(tr);
        appendTopFilesDrawer(tbody, node, 6);

        var shouldExpand = state.expandedDirs[node.id] !== undefined ? state.expandedDirs[node.id] : (indent === 0);
        if (shouldExpand) {
          children.forEach(function (ch) { appendTree(ch, indent + 1); });
        }
      }

      rootNodes.forEach(function (rn) { appendTree(rn, 0); });
    }

    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    card.appendChild(tw);
    root.appendChild(card);
  }

  function renderApplications(root) {
    var r = state.report;
    var card = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "应用空间聚合（与总览严格守恒）"));
    hdr.appendChild(createEl("span", "card-sub", "所有应用行加特殊桶合计等于已解释分配量，点击行可查看分布路径与依据"));
    card.appendChild(hdr);

    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    ["产品", "版本", "主体", "个人/业务数据", "缓存", "日志", "其他", "合计", "依据"].forEach(function (h, i) {
      hr.appendChild(createEl("th", i >= 2 && i <= 7 ? "num" : "", h));
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    var tbody = createEl("tbody");
    (r.applications || []).slice().sort(function (a, b) {
      var cmp = compareByteStrDesc(a.totalBytes, b.totalBytes);
      return cmp !== 0 ? cmp : a.productKey.localeCompare(b.productKey);
    }).forEach(function (app) {
      var tr = createEl("tr");
      tr.appendChild(createEl("td", "", app.name));
      tr.appendChild(createEl("td", "", app.version || "—"));
      ["installBytes", "dataBytes", "cacheBytes", "logBytes", "otherBytes", "totalBytes"].forEach(function (k) {
        var td = createEl("td", "num");
        td.appendChild(byteSpan(app[k]));
        tr.appendChild(td);
      });
      var tdBtn = createEl("td");
      var btn = createEl("button", "btn-ghost", state.expandedDetails["app:" + app.productKey] ? "收起" : "查看依据");
      btn.type = "button";
      btn.addEventListener("click", function () {
        state.expandedDetails["app:" + app.productKey] = !state.expandedDetails["app:" + app.productKey];
        renderAll();
      });
      tdBtn.appendChild(btn);
      tr.appendChild(tdBtn);
      tbody.appendChild(tr);

      if (state.expandedDetails["app:" + app.productKey]) {
        var dtr = createEl("tr");
        var dtd = createEl("td");
        dtd.colSpan = 9;
        var panel = createEl("div", "detail-panel");
        panel.appendChild(createEl("div", "", "产品键：" + app.productKey + " · 范围：" + app.userScope));
        panel.appendChild(createEl("div", "", "命中规则/证据：" + ((app.evidence || []).join("、") || "无")));
        panel.appendChild(createEl("div", "", "主要路径：" + ((app.paths || []).join(" | ") || "无")));
        dtd.appendChild(panel);
        dtr.appendChild(dtd);
        tbody.appendChild(dtr);
      }
    });
    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    card.appendChild(tw);
    root.appendChild(card);
  }

  function renderSystem(root) {
    var r = state.report;
    var card = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "系统空间解释与旁证"));
    hdr.appendChild(createEl("span", "card-sub", "严格区分主账实测与系统旁证，旁证不额外加回卷总量"));
    card.appendChild(hdr);

    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    ["系统项", "口径来源", "状态", "规模", "是否已在主账", "说明与系统设置入口"].forEach(function (h, i) {
      hr.appendChild(createEl("th", i === 3 ? "num" : "", h));
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    var tbody = createEl("tbody");
    (r.systemFacts || []).forEach(function (sf) {
      var tr = createEl("tr");
      tr.appendChild(createEl("td", "", sf.name));
      tr.appendChild(createEl("td", "", sf.source));
      tr.appendChild(createEl("td", "", sf.status));
      var tdB = createEl("td", "num");
      tdB.appendChild(byteSpan(sf.bytes));
      tr.appendChild(tdB);
      tr.appendChild(createEl("td", "", sf.includedInMainLedger ? "已在主账（勿重复加）" : "独立旁证（不加主账）"));
      var tdNote = createEl("td");
      tdNote.appendChild(createEl("div", "", sf.note));
      if (sf.manualPath) {
        tdNote.appendChild(createEl("div", "card-sub", "手动入口：" + sf.manualPath));
      }
      tr.appendChild(tdNote);
      tbody.appendChild(tr);
    });
    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    card.appendChild(tw);
    root.appendChild(card);
  }

  function renderResiduals(root) {
    var r = state.report;
    var card = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "疑似卸载残留核查"));
    hdr.appendChild(createEl("span", "card-sub", "残留置信度与数据风险相互独立：高置信卸载仍可能包含高价值个人数据"));
    card.appendChild(hdr);

    var lowCount = (r.residuals || []).filter(function (x) { return x.status === "low"; }).length;
    if (lowCount > 0) {
      var toggle = createEl("button", "btn-ghost", state.showLowResiduals ? "折叠弱线索 (" + lowCount + ")" : "展开弱线索 (" + lowCount + ")");
      toggle.type = "button";
      toggle.style.marginBottom = "12px";
      toggle.addEventListener("click", function () {
        state.showLowResiduals = !state.showLowResiduals;
        renderAll();
      });
      card.appendChild(toggle);
    }

    var visible = (r.residuals || []).filter(function (x) {
      return state.showLowResiduals || x.status !== "low";
    });

    if (visible.length === 0) {
      card.appendChild(createEl("div", "card-sub", "当前条件下无需要展示的疑似残留记录。"));
    } else {
      var tw = createEl("div", "table-wrap");
      var tbl = createEl("table");
      var thead = createEl("thead");
      var hr = createEl("tr");
      ["产品与版本", "目录", "规模", "置信等级", "数据风险", "证据详情"].forEach(function (h, i) {
        hr.appendChild(createEl("th", i === 2 ? "num" : "", h));
      });
      thead.appendChild(hr);
      tbl.appendChild(thead);

      var tbody = createEl("tbody");
      visible.forEach(function (res) {
        var tr = createEl("tr");
        tr.appendChild(createEl("td", "", res.productName + (res.version ? " (" + res.version + ")" : "")));
        tr.appendChild(createEl("td", "path-cell", res.directoryPath));
        var tdB = createEl("td", "num");
        tdB.appendChild(byteSpan(res.allocatedBytes));
        tr.appendChild(tdB);
        var tdS = createEl("td");
        var rm = RESIDUAL_META[res.status] || RESIDUAL_META.insufficient;
        tdS.appendChild(createEl("span", "pill " + rm.cls, rm.label));
        tr.appendChild(tdS);
        var tdR = createEl("td");
        tdR.appendChild(riskPill(res.risk));
        tr.appendChild(tdR);

        var tdEv = createEl("td");
        tdEv.appendChild(createEl("div", "", "正证据：" + ((res.support || []).join("、") || "无")));
        tdEv.appendChild(createEl("div", "", "反证据：" + ((res.against || []).join("、") || "无")));
        tdEv.appendChild(createEl("div", "", "缺失项：" + ((res.missing || []).join("、") || "无")));
        if (res.retainNotice) {
          tdEv.appendChild(createEl("div", "card-sub", "保留提醒：" + res.retainNotice));
        }
        tr.appendChild(tdEv);
        tbody.appendChild(tr);
      });
      tbl.appendChild(tbody);
      tw.appendChild(tbl);
      card.appendChild(tw);
    }
    root.appendChild(card);
  }

  function renderFiles(root) {
    var r = state.report;
    var th = r.coverage.thresholds || {};

    var summaryCard = createEl("div", "card");
    summaryCard.appendChild(createEl("h2", "card-title", "全盘大文件阈值统计（重叠视图，禁止累加）"));
    var grid = createEl("div", "kpi-grid");
    [
      { label: "≥ 100 MiB（全盘独立统计）", item: th.gte100MiB },
      { label: "≥ 500 MiB（全盘独立统计）", item: th.gte500MiB },
      { label: "≥ 1 GiB（全盘独立统计）", item: th.gte1GiB }
    ].forEach(function (b) {
      var tile = createEl("div", "kpi-tile");
      tile.appendChild(createEl("div", "kpi-label", b.label));
      tile.appendChild(byteSpan(b.item ? b.item.allocatedBytes : "0", "kpi-value"));
      tile.appendChild(createEl("div", "kpi-foot", "对象数：" + (b.item ? b.item.count : 0)));
      grid.appendChild(tile);
    });
    summaryCard.appendChild(grid);
    root.appendChild(summaryCard);

    var listCard = createEl("div", "card");
    var hdr = createEl("div", "card-header");
    hdr.appendChild(createEl("h2", "card-title", "大文件排行"));
    hdr.appendChild(createEl("span", "card-sub", "注意：以下筛选仅作用于已导出的排行记录（前 100），不代表全盘所有匹配文件"));
    listCard.appendChild(hdr);

    var bar = createEl("div", "controls-bar");
    var segRank = createEl("div", "segmented");
    [
      { id: "allocated", label: "按实际分配量" },
      { id: "logical", label: "按逻辑大小" }
    ].forEach(function (m) {
      var b = createEl("button", "seg-btn" + (state.fileRankMode === m.id ? " active" : ""), m.label);
      b.type = "button";
      b.addEventListener("click", function () { state.fileRankMode = m.id; renderAll(); });
      segRank.appendChild(b);
    });
    bar.appendChild(segRank);

    var segSize = createEl("div", "segmented");
    [
      { id: "all", label: "全部" },
      { id: "100m", label: "≥100 MiB" },
      { id: "500m", label: "≥500 MiB" },
      { id: "1g", label: "≥1 GiB" }
    ].forEach(function (m) {
      var b = createEl("button", "seg-btn" + (state.fileSizeFilter === m.id ? " active" : ""), m.label);
      b.type = "button";
      b.addEventListener("click", function () { state.fileSizeFilter = m.id; renderAll(); });
      segSize.appendChild(b);
    });
    bar.appendChild(segSize);

    var tbody = createEl("tbody");
    function renderFileRows() {
      tbody.textContent = "";
      var minBytes = 0n;
      if (state.fileSizeFilter === "100m") minBytes = 104857600n;
      else if (state.fileSizeFilter === "500m") minBytes = 524288000n;
      else if (state.fileSizeFilter === "1g") minBytes = 1073741824n;

      var q = state.fileSearch.trim().toLowerCase();
      var requiredList = state.fileRankMode === "allocated" ? "topAllocated" : "topLogical";
      var rows = (r.files || []).filter(function (f) {
        if (Array.isArray(f.lists) && f.lists.indexOf(requiredList) < 0) return false;
        var keyField = state.fileRankMode === "allocated" ? f.allocatedBytes : f.logicalBytes;
        var bi = toBigInt(keyField);
        if (bi === null) return false;
        if (bi < minBytes) return false;
        if (q) {
          var hay = (f.path + " " + (f.extension || "") + " " + (f.productKey || "")).toLowerCase();
          if (hay.indexOf(q) < 0) return false;
        }
        return true;
      }).sort(function (a, b) {
        var cmp = compareByteStrDesc(
          state.fileRankMode === "allocated" ? a.allocatedBytes : a.logicalBytes,
          state.fileRankMode === "allocated" ? b.allocatedBytes : b.logicalBytes
        );
        return cmp !== 0 ? cmp : a.path.localeCompare(b.path);
      }).slice(0, 100);

      rows.forEach(function (f) {
        var tr = createEl("tr");
        tr.appendChild(createEl("td", "path-cell", f.path));
        var tdA = createEl("td", "num");
        tdA.appendChild(byteSpan(f.allocatedBytes));
        tr.appendChild(tdA);
        var tdL = createEl("td", "num");
        tdL.appendChild(byteSpan(f.logicalBytes));
        tr.appendChild(tdL);
        var tdT = createEl("td");
        (f.tags || []).forEach(function (t) { tdT.appendChild(createEl("span", "tag-chip", t)); });
        tr.appendChild(tdT);
        var tdR = createEl("td");
        tdR.appendChild(riskPill(f.risk));
        tr.appendChild(tdR);
        var tdOp = createEl("td");
        var cp = createEl("button", "btn-ghost", "复制路径");
        cp.type = "button";
        cp.addEventListener("click", function () { copyPath(f.path); });
        tdOp.appendChild(cp);
        tr.appendChild(tdOp);
        tbody.appendChild(tr);
      });
    }

    var input = createEl("input", "search-input");
    input.type = "search";
    input.placeholder = "按路径、扩展名或应用筛选…";
    input.value = state.fileSearch;
    input.addEventListener("input", function (e) {
      state.fileSearch = e.target.value;
      renderFileRows();
    });
    bar.appendChild(input);
    listCard.appendChild(bar);

    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    ["文件路径", "实际分配量", "逻辑大小", "属性与标签", "风险", "操作"].forEach(function (h, i) {
      hr.appendChild(createEl("th", i === 1 || i === 2 ? "num" : "", h));
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    renderFileRows();
    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    listCard.appendChild(tw);
    root.appendChild(listCard);
  }

  function renderRecommendations(root) {
    var r = state.report;
    var sum = r.recommendationSummary || {};

    var sumCard = createEl("div", "card");
    sumCard.appendChild(createEl("h2", "card-title", "去重估算上限汇总（并集计算）"));
    if (sum.unionDedupAvailable) {
      sumCard.appendChild(createEl("div", "card-sub", "以下为跨建议对象并集去重后的保守上限；未人工处理前实际释放量始终未知。"));
      var grid = createEl("div", "kpi-grid");
      grid.style.marginTop = "12px";
      var t1 = createEl("div", "kpi-tile");
      t1.appendChild(createEl("div", "kpi-label", "低风险可检查上限（已去重）"));
      t1.appendChild(byteSpan(sum.lowRiskUpperBoundBytes, "kpi-value"));
      grid.appendChild(t1);

      var t2 = createEl("div", "kpi-tile");
      t2.appendChild(createEl("div", "kpi-label", "全部可估算项并集上限"));
      t2.appendChild(byteSpan(sum.allEstimableUpperBoundBytes, "kpi-value"));
      grid.appendChild(t2);
      sumCard.appendChild(grid);
    } else {
      sumCard.appendChild(createEl("div", "alert-card warn", sum.disabledReason || "无法保证跨建议去重关系，已隐藏全盘合并上限。"));
    }
    root.appendChild(sumCard);

    var card = createEl("div", "card");
    card.appendChild(createEl("h2", "card-title", "分层处理建议（低 → 中 → 高 → 受保护 → 未知）"));
    var tw = createEl("div", "table-wrap");
    var tbl = createEl("table");
    var thead = createEl("thead");
    var hr = createEl("tr");
    ["风险", "建议项", "候选规模", "估算上限", "可能影响与不确定性", "推荐人工入口"].forEach(function (h, i) {
      hr.appendChild(createEl("th", i === 2 || i === 3 ? "num" : "", h));
    });
    thead.appendChild(hr);
    tbl.appendChild(thead);

    var tbody = createEl("tbody");
    (r.recommendations || []).forEach(function (rec) {
      var tr = createEl("tr");
      var tdR = createEl("td");
      tdR.appendChild(riskPill(rec.risk));
      tr.appendChild(tdR);
      var tdT = createEl("td");
      tdT.appendChild(createEl("div", "", rec.title));
      tdT.appendChild(createEl("div", "card-sub", "范围：" + rec.scopeRef));
      tr.appendChild(tdT);
      var tdC = createEl("td", "num");
      tdC.appendChild(byteSpan(rec.candidateBytes));
      tr.appendChild(tdC);
      var tdU = createEl("td", "num");
      tdU.appendChild(rec.upperBoundBytes === null ? createEl("span", "", "不可估算") : byteSpan(rec.upperBoundBytes));
      tr.appendChild(tdU);
      var tdImp = createEl("td");
      tdImp.appendChild(createEl("div", "", "影响：" + rec.impact));
      tdImp.appendChild(createEl("div", "card-sub", "不确定性：" + rec.uncertainty));
      tr.appendChild(tdImp);
      tr.appendChild(createEl("td", "", rec.manualStep));
      tbody.appendChild(tr);
    });
    tbl.appendChild(tbody);
    tw.appendChild(tbl);
    card.appendChild(tw);
    root.appendChild(card);

    // Issues summary section
    if ((r.issuesSummary || []).length > 0) {
      var issCard = createEl("div", "card");
      issCard.appendChild(createEl("h2", "card-title", "扫描受限与问题汇总"));
      var twi = createEl("div", "table-wrap");
      var tbli = createEl("table");
      var theadi = createEl("thead");
      var hri = createEl("tr");
      ["阶段", "原因", "错误码", "次数", "样本路径"].forEach(function (h, i) {
        hri.appendChild(createEl("th", i === 3 ? "num" : "", h));
      });
      theadi.appendChild(hri);
      tbli.appendChild(theadi);
      var tbi = createEl("tbody");
      r.issuesSummary.forEach(function (iss) {
        var tr = createEl("tr");
        tr.appendChild(createEl("td", "", iss.stage));
        tr.appendChild(createEl("td", "", iss.reason));
        tr.appendChild(createEl("td", "", iss.errorCode === null || iss.errorCode === undefined ? "—" : String(iss.errorCode)));
        tr.appendChild(createEl("td", "num", String(iss.count) + (iss.truncated ? "（已截断）" : "")));
        var samplePaths = (iss.samples || []).map(function (s) { return s.path; }).join(" ; ");
        tr.appendChild(createEl("td", "path-cell", samplePaths));
        tbi.appendChild(tr);
      });
      tbli.appendChild(tbi);
      twi.appendChild(tbli);
      issCard.appendChild(twi);
      root.appendChild(issCard);
    }
  }

  function renderAll() {
    renderNav();
    renderTopbar();
    renderGlobalAlerts();
    var root = document.getElementById("view-root");
    root.textContent = "";
    if (state.activePage === "overview") renderOverview(root);
    else if (state.activePage === "directories") renderDirectories(root);
    else if (state.activePage === "applications") renderApplications(root);
    else if (state.activePage === "system") renderSystem(root);
    else if (state.activePage === "residuals") renderResiduals(root);
    else if (state.activePage === "files") renderFiles(root);
    else if (state.activePage === "recommendations") renderRecommendations(root);
  }

  try {
    state.report = decodePayload();
    renderAll();
  } catch (err) {
    var root = document.getElementById("view-root");
    if (root) {
      root.textContent = "报告数据解析失败：" + String(err);
    }
  }
})();
