(() => {
    "use strict";

    const byId = id => document.getElementById(id);
    const data = JSON.parse(byId("studio-data").textContent);
    const { source, segments, labels } = data;
    const layout = byId("layout");
    const originalPane = byId("original-pane");
    const sourcePane = byId("source");
    const blocks = byId("blocks");
    const tree = byId("tree");
    const copyTools = byId("copy-tools");
    const graph = new window.StudioGraph(tree);
    const initialTypes = new Set([
        "Sentence", "MainClause", "Subject", "Predicate", "DirectObject", "IndirectObject", "Complement", "Adverbial"
    ]);
    const clauseTypes = new Set(["Sentence", "MainClause", "SubordinateClause", "CoordinateClause"]);
    const nodes = [];
    const children = data.nodes.map(() => []);
    const roots = [];
    const junctions = new Set(data.junctions || []);
    const modifierGroups = new Set(data.modifierGroups || []);

    data.nodes.forEach(([parent, start, length, type, label, excerpt, explanation, summary, translation], id) => {
        const parentId = parent < 0 ? null : parent;
        const depth = parentId === null ? 0 : nodes[parentId].depth + 1;
        const withinJunction = parentId !== null && (junctions.has(parentId) || nodes[parentId].withinJunction);
        nodes.push({ id, parentId, start, length, type, label, excerpt, explanation, summary, translation, depth, withinJunction, span: [start, length] });
        (parentId === null ? roots : children[parentId]).push(id);
    });

    const specificity = nodes.filter(node => !junctions.has(node.id)).sort((a, b) => a.length - b.length || b.depth - a.depth);
    const opened = new Set(data.opened);
    const closed = new Set(data.closed);
    let depth = data.depth;
    let selected = data.selected;
    let selection = data.selection;
    let focus = data.focus;
    let mode = data.mode;
    let visible = data.visible.map(id => nodes[id]);
    let shown = new Set(data.visible);
    let expanded = new Set(visible.map(node => node.parentId));
    let blockCards = new Map();
    let selectedBlockCard;
    let renderedBlocks = null;
    let renderedTree = null;
    let renderedSelection;
    let renderedFocus;
    let sourceRuns = [];
    let selectingPointer = null;
    let selectionFrame = 0;
    let pendingPoint;
    let pendingGesture = false;
    let full = false;
    let nativeFullscreen = false;
    let beforeFocus = null;
    let copyTimer = 0;

    if (data.language) sourcePane.lang = data.language;

    const contains = (outer, inner) => outer[0] <= inner[0] &&
        (inner[1] === 0 ? inner[0] < outer[0] + outer[1] : inner[0] + inner[1] <= outer[0] + outer[1]);
    const slice = ([start, length]) => source.slice(start, start + length);
    const sameRange = (first, second) => first === second ||
        (first != null && second != null && first[0] === second[0] && first[1] === second[1]);
    const inFocus = span => !focus || contains(focus, span) || contains(span, focus);
    const byDepth = node => depth !== null ? node.depth <= depth :
        !node.withinJunction && node.depth <= 2 && initialTypes.has(node.type);
    const isJunctionPoint = id => junctions.has(id) && expanded.has(id);

    function updateVisible() {
        const list = [];
        function visit(id, locallyVisible) {
            const node = nodes[id];
            if ((!locallyVisible && !byDepth(node)) || !inFocus(node.span)) return;
            list.push(node);
            if (closed.has(id)) return;
            for (const child of children[id]) visit(child, opened.has(id));
        }

        for (const id of roots) visit(id, true);
        if (list.length === visible.length && list.every((node, i) => node === visible[i])) return;
        visible = list;
        shown = new Set(list.map(node => node.id));
        expanded = new Set(list.map(node => node.parentId));
    }

    function levels() {
        let deepest = 0;
        let shallowest = Infinity;
        for (const node of visible) {
            deepest = Math.max(deepest, node.depth);
            if (node.depth < shallowest && children[node.id].some(id => inFocus(nodes[id].span) && !shown.has(id))) {
                shallowest = node.depth;
            }
        }
        const mixed = shallowest < deepest;
        return {
            previous: deepest === 0 ? null : mixed ? shallowest : deepest - 1,
            next: !Number.isFinite(shallowest) ? null : mixed ? deepest : deepest + 1
        };
    }

    function setDepth(next) {
        depth = next;
        opened.clear();
        closed.clear();
        refreshStructure();
    }

    function moveLevel(direction) {
        const next = levels()[direction];
        if (next !== null) setDepth(next);
    }

    function toggleBranch(id) {
        if (!children[id].length) return;
        if (expanded.has(id)) {
            opened.delete(id);
            closed.add(id);
        } else {
            closed.delete(id);
            opened.add(id);
            for (const child of children[id]) closed.add(child);
        }
        refreshStructure();
    }

    function makeCard(node) {
        const hasChildren = children[node.id].length > 0;
        const isExpanded = expanded.has(node.id);
        const point = isJunctionPoint(node.id);
        const card = document.createElement(point ? "button" : "div");
        card.className = "card";
        card.dataset.node = node.id;
        card.dataset.type = node.type;
        card.style.setProperty("--indent", String(Math.min(node.depth, 8)));
        if (point) {
            card.classList.add("branch-junction");
            card.type = "button";
            card.dataset.toggle = node.id;
            card.setAttribute("aria-label", labels.collapseBranch);
            card.setAttribute("aria-expanded", "true");
            return card;
        }

        const choice = document.createElement("button");
        choice.type = "button";
        choice.className = "card-choice";
        choice.setAttribute("aria-pressed", "false");
        const hint = node.translation || node.explanation;
        if (hint) choice.title = hint;
        const label = document.createElement("span");
        label.className = "card-label";
        if (node.parentId !== null && !junctions.has(node.parentId)) {
            const siblings = children[node.parentId].filter(id => shown.has(id));
            label.append(branchNumber(siblings.indexOf(node.id) + 1));
        }
        label.append(node.label);
        choice.append(label);
        if (node.summary) {
            const summary = document.createElement("span");
            summary.className = "card-summary";
            summary.textContent = node.summary;
            choice.append(summary);
        }
        const text = document.createElement("span");
        text.className = "card-text";
        const body = (isExpanded || modifierGroups.has(node.id)) && node.excerpt ? node.excerpt : slice(node.span);
        const offsets = data.branchMarks?.[node.id];
        if (isExpanded && offsets) {
            const visibleChildren = children[node.id].map((id, index) => ({ id, locations: offsets[index] || [] }))
                .filter(item => shown.has(item.id))
                .flatMap((item, index) => item.locations.map(([offset, remove]) => ({ offset, remove, number: index + 1 })))
                .sort((first, second) => first.offset - second.offset);
            let cursor = 0;
            for (const { offset, remove, number } of visibleChildren) {
                text.append(body.slice(cursor, offset), branchNumber(number));
                cursor = Math.max(cursor, offset + remove);
            }
            text.append(body.slice(cursor));
        } else text.textContent = body;
        choice.append(text);
        card.append(choice);

        if (hasChildren) {
            const disclosure = document.createElement("button");
            disclosure.type = "button";
            disclosure.className = "disclosure";
            disclosure.dataset.toggle = node.id;
            disclosure.textContent = isExpanded ? "−" : "+";
            disclosure.title = isExpanded ? labels.collapseBranch : labels.expandBranch;
            disclosure.setAttribute("aria-label", disclosure.title);
            disclosure.setAttribute("aria-expanded", String(isExpanded));
            card.append(disclosure);
        }
        return card;
    }

    function branchNumber(number) {
        const marker = document.createElement("span");
        marker.className = "branch-number";
        marker.textContent = " [" + number + "] ";
        return marker;
    }

    function showSelection(reveal) {
        if (mode === "tree") {
            graph.select(selected, reveal);
            return;
        }
        const card = blockCards.get(selected);
        if (selectedBlockCard && selectedBlockCard !== card) {
            selectedBlockCard.classList.remove("selected");
            selectedBlockCard.firstElementChild.setAttribute("aria-pressed", "false");
        }
        selectedBlockCard = card;
        if (!card) return;
        card.classList.add("selected");
        card.firstElementChild.setAttribute("aria-pressed", "true");
        if (reveal) card.scrollIntoView({ block: "nearest", inline: "nearest" });
    }

    function renderActiveView(reveal) {
        if (mode === "tree") {
            if (renderedTree !== visible) {
                graph.render(visible, makeCard, selected);
                renderedTree = visible;
            }
        } else if (renderedBlocks !== visible) {
            const active = document.activeElement;
            const activeCard = active?.closest(".card");
            const keepFocus = activeCard && blocks.contains(activeCard);
            const fragment = document.createDocumentFragment();
            blockCards = new Map();
            for (const node of visible) {
                const card = makeCard(node);
                blockCards.set(node.id, card);
                fragment.append(card);
            }
            blocks.replaceChildren(fragment);
            renderedBlocks = visible;
            if (keepFocus) {
                const selector = active.matches(".disclosure") ? ".disclosure" : ".card-choice";
                blockCards.get(Number(activeCard.dataset.node))?.querySelector(selector)?.focus({ preventScroll: true });
            }
        }
        showSelection(reveal);
    }

    function setLabel(button, label) {
        button.title = label;
        button.setAttribute("aria-label", label);
    }

    function updateControls() {
        blocks.hidden = mode !== "blocks";
        tree.hidden = mode !== "tree";
        byId("zoom-tools").hidden = mode !== "tree";
        byId("show-blocks").setAttribute("aria-pressed", String(mode === "blocks"));
        byId("show-tree").setAttribute("aria-pressed", String(mode === "tree"));

        const adjacent = levels();
        byId("previous").disabled = adjacent.previous === null;
        byId("next").disabled = adjacent.next === null;
        const all = byId("toggle-all");
        const allVisible = visible.length === nodes.filter(node => inFocus(node.span)).length;
        all.disabled = !nodes.some(node => node.parentId !== null && inFocus(node.span));
        all.setAttribute("aria-pressed", String(allVisible));
        const glyph = all.querySelector("[data-glyph]");
        if (glyph) glyph.textContent = allVisible ? "⊟" : "⊞";
        setLabel(all, allVisible ? labels.collapseAll : labels.expandAll);

        const focusButton = byId("focus");
        focusButton.setAttribute("aria-pressed", String(Boolean(focus)));
        focusButton.textContent = focus ? labels.exitFocus : labels.focus;
        setLabel(focusButton, focusButton.textContent);
        const focusCaption = byId("focus-caption");
        focusCaption.hidden = !focus;
        if (focus) {
            const words = Array.from(slice(focus).trim().replace(/\s+/g, " "));
            const excerpt = words.length > 38 ? words.slice(0, 38).join("").trimEnd() + "…" : words.join("");
            focusCaption.textContent = labels.focusCaption.replace("{0}", () => excerpt);
        }
        byId("copy-selection").disabled = !selection;
        byId("copy-explanation").disabled = !nodes[selected]?.explanation;
    }

    function refreshStructure(reveal = false) {
        updateVisible();
        updateControls();
        renderActiveView(reveal);
    }

    function renderSource() {
        if (sameRange(renderedSelection, selection) && sameRange(renderedFocus, focus)) return;

        const points = [0, source.length];
        if (selection) points.push(selection[0], selection[0] + selection[1]);
        if (focus) {
            for (const edge of [focus[0], focus[0] + focus[1]]) {
                if (!selection || edge < selection[0] || edge > selection[0] + selection[1]) points.push(edge);
            }
        }
        points.sort((a, b) => a - b);
        const fragment = document.createDocumentFragment();
        sourceRuns = [];
        for (let i = 1; i < points.length; i++) {
            const start = points[i - 1];
            const end = points[i];
            if (start === end) continue;
            const span = [start, end - start];
            const text = document.createTextNode(slice(span));
            sourceRuns.push({ text, start, end });
            if (selection && contains(selection, span)) {
                const mark = document.createElement("mark");
                mark.append(text);
                fragment.append(mark);
            } else if (focus && !contains(focus, span)) {
                const muted = document.createElement("span");
                muted.className = "muted";
                muted.append(text);
                fragment.append(muted);
            } else {
                fragment.append(text);
            }
        }
        sourcePane.replaceChildren(fragment);
        renderedSelection = selection;
        renderedFocus = focus;
    }

    function choose(id, span, revealCard) {
        selection = span?.[1] ? span : null;
        selected = id;
        if (focus && selection && !inFocus(selection)) focus = focusScope(nodes[id], selection);
        for (let child = nodes[id]; child && child.parentId !== null; child = nodes[child.parentId]) {
            closed.delete(child.parentId);
            if (!byDepth(child)) opened.add(child.parentId);
        }
        renderSource();
        refreshStructure(revealCard);
    }

    function showOriginalSelection() {
        if (!full) sourcePane.querySelector("mark")?.scrollIntoView({ block: "nearest", inline: "nearest" });
    }

    function chooseCard(id) {
        if (!nodes[id] || isJunctionPoint(id)) return;
        const browserSelection = window.getSelection();
        if (browserSelection?.anchorNode && sourcePane.contains(browserSelection.anchorNode)) browserSelection.removeAllRanges();
        choose(id, nodes[id].span, false);
        showOriginalSelection();
    }

    function sourceOffset(container, offset) {
        const run = sourceRuns.find(item => item.text === container);
        if (run) return run.start + Math.min(offset, run.end - run.start);
        const preceding = document.createRange();
        preceding.setStart(sourcePane, 0);
        preceding.setEnd(container, offset);
        return preceding.toString().length;
    }

    function restoreNativeRange(start, end, backward) {
        const first = sourceRuns.find(run => run.start <= start && start <= run.end);
        const last = sourceRuns.find(run => run.start <= end && end <= run.end);
        if (!first || !last) return;
        const selected = window.getSelection();
        if (backward) selected.setBaseAndExtent(last.text, end - last.start, first.text, start - first.start);
        else selected.setBaseAndExtent(first.text, start - first.start, last.text, end - last.start);
    }

    function syncSourceSelection(point, fromSourceGesture) {
        const browserSelection = window.getSelection();
        if (full || !browserSelection?.rangeCount) return;
        let range = browserSelection.getRangeAt(0);
        if (point && range.collapsed) range = document.caretRangeFromPoint?.(point.x, point.y) ?? range;
        const insideStart = sourcePane.contains(range.startContainer);
        const insideEnd = sourcePane.contains(range.endContainer);
        if ((!insideStart || !insideEnd) &&
            (!fromSourceGesture || range.collapsed || !range.intersectsNode(sourcePane))) return;
        const start = insideStart ? sourceOffset(range.startContainer, range.startOffset) : 0;
        const end = insideEnd ? sourceOffset(range.endContainer, range.endOffset) : source.length;
        const span = [start, end - start];
        const node = specificity.find(item => contains(item.span, span));
        const next = start === end && node ? node.span : span;
        const backward = !range.collapsed && browserSelection.anchorNode === range.endContainer &&
            browserSelection.anchorOffset === range.endOffset;
        if (selected === (node?.id ?? null) && sameRange(selection, next)) {
            if (!insideStart || !insideEnd) restoreNativeRange(start, end, backward);
            return;
        }
        choose(node?.id ?? null, next, true);
        if (start !== end) restoreNativeRange(start, end, backward);
    }

    function queueSourceSelection(point, fromSourceGesture = false) {
        if (point) pendingPoint = point;
        pendingGesture ||= fromSourceGesture;
        if (selectionFrame) return;
        selectionFrame = requestAnimationFrame(() => {
            const clicked = pendingPoint;
            const gesture = pendingGesture;
            pendingPoint = undefined;
            pendingGesture = false;
            selectionFrame = 0;
            if (selectingPointer !== null) return;
            syncSourceSelection(clicked, gesture);
            sourcePane.classList.remove("is-selecting");
        });
    }

    function focusScope(node, span) {
        while (node && !clauseTypes.has(node.type)) node = nodes[node.parentId];
        let segment;
        for (const item of segments) {
            if ((!span || contains(item, span)) && (!segment || item[1] < segment[1])) segment = item;
        }
        if (node && (!segment || node.length <= segment[1])) return node.span;
        return segment ?? (span?.[1] ? span : [0, source.length]);
    }

    function toggleFocus(reveal = true) {
        if (focus) {
            focus = null;
            renderSource();
            refreshStructure();
            if (beforeFocus) {
                [sourcePane.scrollTop, blocks.scrollTop] = beforeFocus;
                beforeFocus = null;
            }
            return;
        }
        beforeFocus = [sourcePane.scrollTop, blocks.scrollTop];
        focus = focusScope(nodes[selected], selection ?? [0, 0]);
        renderSource();
        refreshStructure(reveal);
        if (reveal) showOriginalSelection();
    }

    function applyFullscreen(enabled) {
        full = enabled;
        layout.classList.toggle("structure-only", enabled);
        const button = byId("full");
        button.setAttribute("aria-pressed", String(enabled));
        setLabel(button, enabled ? labels.exitFull : labels.full);
    }

    function toggleFullscreen() {
        if (full) {
            applyFullscreen(false);
            if (document.fullscreenElement) document.exitFullscreen?.().catch(() => {});
        } else {
            applyFullscreen(true);
            document.documentElement.requestFullscreen?.().catch(() => {});
        }
    }

    document.addEventListener("fullscreenchange", () => {
        if (document.fullscreenElement) nativeFullscreen = full;
        else if (nativeFullscreen) {
            nativeFullscreen = false;
            applyFullscreen(false);
        }
    });

    async function copy(text) {
        if (!text) return;
        let success = false;
        try {
            await navigator.clipboard.writeText(text);
            success = true;
        } catch {
            const active = document.activeElement;
            const selection = window.getSelection();
            const range = selection?.rangeCount ? selection.getRangeAt(0).cloneRange() : null;
            const editor = document.createElement("textarea");
            editor.value = text;
            editor.style.cssText = "position:fixed;inset:0 auto auto 0;opacity:0";
            document.body.append(editor);
            try {
                editor.select();
                success = document.execCommand("copy");
            } catch {}
            finally {
                editor.remove();
                active?.focus({ preventScroll: true });
                if (range) {
                    selection.removeAllRanges();
                    selection.addRange(range);
                }
            }
        }
        const notice = byId("copy-status");
        notice.textContent = success ? labels.copied : labels.copyFailed;
        copyTools.open = false;
        clearTimeout(copyTimer);
        copyTimer = setTimeout(() => { notice.textContent = ""; }, 2400);
    }

    function resetDivider() {
        for (const key of ["--original-size", "--original-height"]) layout.style.removeProperty(key);
    }

    const divider = byId("divider");
    function dividerPosition() {
        const original = originalPane.getBoundingClientRect();
        const split = layout.getBoundingClientRect();
        const stacked = divider.getBoundingClientRect().width > divider.getBoundingClientRect().height;
        return {
            stacked,
            origin: stacked ? split.top : split.left,
            size: stacked ? split.height : split.width,
            current: (stacked ? original.height / split.height : original.width / split.width) * 100
        };
    }

    function resizeDivider(position, percentage) {
        const next = Math.max(20, Math.min(75, percentage));
        layout.style.setProperty(position.stacked ? "--original-height" : "--original-size", next + "%");
        divider.setAttribute("aria-valuenow", String(Math.round(next)));
    }

    divider.addEventListener("pointerdown", event => {
        if (event.button !== 0) return;
        divider.setPointerCapture(event.pointerId);
        event.preventDefault();
    });
    divider.addEventListener("pointermove", event => {
        if (!divider.hasPointerCapture(event.pointerId)) return;
        const position = dividerPosition();
        const axis = position.stacked ? event.clientY : event.clientX;
        if (position.size > 0) resizeDivider(position, 100 * (axis - position.origin) / position.size);
    });
    divider.addEventListener("dblclick", resetDivider);
    divider.addEventListener("keydown", event => {
        if (event.ctrlKey || event.metaKey) return;
        const position = dividerPosition();
        const decrease = position.stacked ? "ArrowUp" : "ArrowLeft";
        const increase = position.stacked ? "ArrowDown" : "ArrowRight";
        if (event.key !== decrease && event.key !== increase) return;
        event.preventDefault();
        resizeDivider(position, position.current + (event.key === decrease ? -4 : 4));
    });

    for (const pane of [blocks, tree]) {
        pane.addEventListener("click", event => {
            const toggle = event.target.closest("[data-toggle]");
            const card = event.target.closest("[data-node]");
            if (toggle) toggleBranch(Number(toggle.dataset.toggle));
            else if (card) chooseCard(Number(card.dataset.node));
        });
        pane.addEventListener("dblclick", event => {
            const card = event.target.closest("[data-node]");
            if (!event.target.closest("[data-toggle]") && card) toggleBranch(Number(card.dataset.node));
        });
        pane.addEventListener("keydown", event => {
            if (event.ctrlKey || event.metaKey || event.altKey) return;
            const direction = event.key === "ArrowDown" ? 1 : event.key === "ArrowUp" ? -1 : 0;
            const id = event.target.closest("[data-node]")?.dataset.node;
            if (!direction || id === undefined) return;
            const cards = visible.filter(node => !isJunctionPoint(node.id));
            const adjacent = cards[cards.findIndex(node => node.id === Number(id)) + direction];
            if (!adjacent) return;
            event.preventDefault();
            chooseCard(adjacent.id);
            pane.querySelector('[data-node="' + adjacent.id + '"] .card-choice')?.focus();
        });
    }

    sourcePane.addEventListener("pointerdown", event => {
        if (event.button !== 0 || selectingPointer !== null) return;
        selectingPointer = event.pointerId;
        sourcePane.classList.add("is-selecting");
        // A fresh gesture can start inside the previous native text selection.
        // Clear that range so the browser selects text instead of dragging it.
        const previous = window.getSelection();
        if (!event.shiftKey && previous && !previous.isCollapsed && sourcePane.contains(previous.anchorNode))
            previous.removeAllRanges();
    });
    document.addEventListener("pointerup", event => {
        if (event.button !== 0) return;
        const withinSource = sourcePane.contains(event.target);
        const fromSource = event.pointerId === selectingPointer;
        if (!fromSource && !withinSource) return;
        if (fromSource) selectingPointer = null;
        queueSourceSelection(withinSource ? { x: event.clientX, y: event.clientY } : undefined, fromSource);
    });
    function cancelSourceGesture() {
        selectingPointer = null;
        sourcePane.classList.remove("is-selecting");
    }
    document.addEventListener("pointercancel", event => {
        if (event.pointerId === selectingPointer) cancelSourceGesture();
    });
    window.addEventListener("blur", cancelSourceGesture);
    document.addEventListener("selectionchange", () => {
        const range = window.getSelection();
        if (selectingPointer === null && range && !range.isCollapsed && sourcePane.contains(range.anchorNode) &&
            sourcePane.contains(range.focusNode)) queueSourceSelection();
    });

    byId("show-blocks").onclick = () => { mode = "blocks"; updateControls(); renderActiveView(false); };
    byId("show-tree").onclick = () => { mode = "tree"; updateControls(); renderActiveView(false); };
    byId("previous").onclick = () => moveLevel("previous");
    byId("next").onclick = () => moveLevel("next");
    byId("toggle-all").onclick = () => setDepth(visible.length === nodes.filter(node => inFocus(node.span)).length ? 0 : Infinity);
    byId("focus").onclick = () => toggleFocus();
    byId("full").onclick = toggleFullscreen;
    byId("copy-original").onclick = () => copy(source);
    byId("copy-selection").onclick = () => copy(selection && slice(selection));
    byId("copy-explanation").onclick = () => copy(nodes[selected]?.explanation);
    byId("copy-structure").onclick = () => copy(nodes.map(node =>
        isJunctionPoint(node.id) ? "" : "  ".repeat(Math.min(node.depth, 12)) + "- " + node.label + " " + slice(node.span)).filter(Boolean).join("\n"));
    const print = byId("print");
    if (print) print.onclick = () => {
        const menu = print.closest("details");
        if (menu) menu.open = false;
        window.print();
    };

    document.addEventListener("keydown", event => {
        if (event.defaultPrevented) return;
        if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey &&
            (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
            event.preventDefault();
            moveLevel(event.key === "ArrowRight" ? "next" : "previous");
        } else if (event.key === "F11") {
            event.preventDefault();
            toggleFullscreen();
        } else if (event.key === "Escape" && (copyTools.open || focus || full)) {
            event.preventDefault();
            if (copyTools.open) copyTools.open = false;
            else if (full) toggleFullscreen();
            else toggleFocus(false);
        }
    });

    renderSource();
    updateControls();
    renderActiveView(false);
})();
