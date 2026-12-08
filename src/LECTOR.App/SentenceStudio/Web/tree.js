(() => {
    "use strict";

    const svgNamespace = "http://www.w3.org/2000/svg";
    const margin = 22;
    const columnGap = 46;
    const rowGap = 18;
    const maxZoom = 2.5;
    const minZoom = 0.1;

    function svg(tag) {
        return document.createElementNS(svgNamespace, tag);
    }

    window.StudioGraph = class StudioGraph {
        constructor(viewport) {
            this.viewport = viewport;
            this.stage = viewport.querySelector("#stage");
            this.zoomIn = document.getElementById("zoom-in");
            this.zoomOut = document.getElementById("zoom-out");
            this.zoomValue = document.getElementById("zoom-value");
            this.fitButton = document.getElementById("fit");
            this.scale = 1;
            this.ids = [];
            this.items = new Map();
            this.selected = null;

            this.zoomIn.addEventListener("click", () => this.zoomBy(1.2));
            this.zoomOut.addEventListener("click", () => this.zoomBy(1 / 1.2));
            this.fitButton.addEventListener("click", () => this.fit());
            viewport.addEventListener("wheel", event => {
                if (!event.ctrlKey || !event.deltaY) return;
                event.preventDefault();
                const bounds = viewport.getBoundingClientRect();
                this.zoomBy(event.deltaY < 0 ? 1.14 : 1 / 1.14,
                    event.clientX - bounds.left, event.clientY - bounds.top);
            }, { passive: false });

            viewport.addEventListener("pointerdown", event => {
                if (event.pointerType !== "mouse" ||
                    (event.button !== 1 && (event.button !== 0 || event.target.closest(".card")))) return;
                event.preventDefault();
                this.pan = {
                    id: event.pointerId, x: event.clientX, y: event.clientY,
                    left: viewport.scrollLeft, top: viewport.scrollTop
                };
                viewport.setPointerCapture(event.pointerId);
                viewport.classList.add("panning");
            });
            viewport.addEventListener("pointermove", event => {
                const pan = this.pan;
                if (pan?.id !== event.pointerId) return;
                viewport.scrollLeft = pan.left + pan.x - event.clientX;
                viewport.scrollTop = pan.top + pan.y - event.clientY;
            });
            viewport.addEventListener("lostpointercapture", () => {
                this.pan = null;
                viewport.classList.remove("panning");
            });
        }

        render(nodes, makeCard, selectedId) {
            if (nodes.length === this.ids.length && nodes.every((node, i) => this.ids[i] === node.id)) {
                this.select(selectedId);
                return;
            }

            const viewport = this.viewport;
            const left = viewport.scrollLeft, top = viewport.scrollTop;
            const previous = this.items.get(selectedId);
            const anchor = previous && this.intersectsViewport(previous, left, top) ? previous : null;
            const active = document.activeElement;
            const activeId = active?.closest(".graph-card")?.dataset.node;
            const focusSelector = active?.classList.contains("disclosure") ? ".disclosure" : ".card-choice";
            const firstLayout = !this.paper && nodes.length > 0;
            const paper = document.createElement("div");
            paper.className = "graph-paper";
            const edges = svg("svg");
            edges.classList.add("edges");
            edges.setAttribute("aria-hidden", "true");
            edges.setAttribute("focusable", "false");
            const lines = svg("path");
            const chosenLines = svg("path");
            chosenLines.classList.add("chosen");
            edges.append(lines, chosenLines);
            paper.append(edges);

            const items = new Map();
            for (const node of nodes) {
                const card = makeCard(node);
                card.classList.add("graph-card");
                const characters = card.querySelector(".card-text")?.textContent.length ?? 0;
                const width = card.classList.contains("branch-junction") ? 12 : Math.round(Math.min(352, 188 + characters * 2));
                card.style.width = width + "px";
                paper.append(card);
                items.set(node.id, { card, width, children: [] });
            }
            const roots = [];
            for (const node of nodes) {
                const item = items.get(node.id);
                const parent = items.get(node.parentId);
                if (parent) parent.children.push(item);
                else roots.push(item);
            }

            this.stage.replaceChildren(paper);
            this.paper = paper;
            this.items = items;
            this.ids = nodes.map(node => node.id);
            this.chosenLines = chosenLines;
            this.selected = null;

            // The browser lays out the cards once, before any writes to their coordinates.
            for (const item of items.values()) item.height = item.card.offsetHeight;
            const { width, height, curves } = this.position(roots);
            this.width = width;
            this.height = height;
            paper.style.width = width + "px";
            paper.style.height = height + "px";
            edges.setAttribute("width", width);
            edges.setAttribute("height", height);
            lines.setAttribute("d", curves.join(""));

            const next = anchor && items.get(selectedId);
            if (firstLayout) this.fit(true);
            else this.resize(this.scale, next ? left + (next.x - anchor.x) * this.scale : left,
                next ? top + (next.y - anchor.y) * this.scale : top);
            this.select(selectedId);

            if (activeId !== undefined) {
                const replacement = [...items.values()].find(item => item.card.dataset.node === activeId);
                replacement?.card.querySelector(focusSelector)?.focus({ preventScroll: true });
            }
        }

        position(roots) {
            const widths = [];
            const curves = [];
            for (const root of roots) measure(root, 0);

            let width = margin;
            const columns = widths.map(columnWidth => {
                const left = width;
                width += columnWidth + columnGap;
                return left;
            });
            let bottom = margin;
            for (const root of roots) {
                place(root, 0, bottom);
                bottom += root.branchHeight + rowGap;
            }
            return {
                width: roots.length ? width - columnGap + margin : 0,
                height: roots.length ? bottom - rowGap + margin : 0,
                curves
            };

            function measure(item, depth) {
                widths[depth] = Math.max(widths[depth] ?? 0, item.width);
                item.childrenHeight = 0;
                for (const child of item.children) {
                    measure(child, depth + 1);
                    item.childrenHeight += child.branchHeight + rowGap;
                }
                item.childrenHeight = Math.max(0, item.childrenHeight - rowGap);
                item.branchHeight = Math.max(item.height, item.childrenHeight);
            }

            function place(item, depth, top, parent) {
                const center = top + item.branchHeight / 2;
                item.x = columns[depth];
                item.y = center - item.height / 2;
                item.card.style.left = item.x + "px";
                item.card.style.top = item.y + "px";
                if (parent) {
                    const startX = parent.x + parent.width;
                    const startY = parent.y + parent.height / 2;
                    const bend = (startX + item.x) / 2;
                    item.curve = `M${startX} ${startY}C${bend} ${startY} ${bend} ${center} ${item.x} ${center}`;
                    curves.push(item.curve);
                }
                let childTop = center - item.childrenHeight / 2;
                for (const child of item.children) {
                    place(child, depth + 1, childTop, item);
                    childTop += child.branchHeight + rowGap;
                }
            }
        }

        select(id, reveal = false) {
            const old = this.items.get(this.selected);
            const current = this.items.get(id);
            if (id !== this.selected) {
                mark(old, false);
                mark(current, true);
                const links = current ? [current.curve, ...current.children.map(child => child.curve)] : [];
                this.chosenLines?.setAttribute("d", links.filter(Boolean).join(""));
                this.selected = id;
            }
            if (reveal && current) this.reveal(current);

            function mark(item, selected) {
                if (!item) return;
                item.card.classList.toggle("selected", selected);
                item.card.querySelector(".card-choice")?.setAttribute("aria-pressed", selected);
            }
        }

        intersectsViewport(item, left, top) {
            const scale = this.scale;
            return item.x * scale < left + this.viewport.clientWidth &&
                (item.x + item.width) * scale > left && item.y * scale < top + this.viewport.clientHeight &&
                (item.y + item.height) * scale > top;
        }

        reveal(item) {
            const scale = this.scale, viewport = this.viewport;
            viewport.scrollLeft = revealAxis(viewport.scrollLeft, viewport.clientWidth, item.x * scale, item.width * scale);
            viewport.scrollTop = revealAxis(viewport.scrollTop, viewport.clientHeight, item.y * scale, item.height * scale);

            function revealAxis(offset, viewportSize, start, size) {
                if (start >= offset && start + size <= offset + viewportSize) return offset;
                if (start < offset || size >= viewportSize) return start - 12;
                return start + size - viewportSize + 12;
            }
        }

        fit(auto = false) {
            const { clientWidth, clientHeight } = this.viewport;
            if (!this.width || !clientWidth || !clientHeight) return;
            const scale = Math.min(1, clientWidth / this.width, clientHeight / this.height);
            this.resize(auto ? Math.max(0.65, scale) : scale, 0, 0);
        }

        zoomBy(factor, x = this.viewport.clientWidth / 2, y = this.viewport.clientHeight / 2) {
            if (!this.width) return;
            const scale = Math.min(maxZoom, Math.max(Math.min(this.scale, minZoom), this.scale * factor));
            const multiplier = scale / this.scale;
            this.resize(scale, (this.viewport.scrollLeft + x) * multiplier - x,
                (this.viewport.scrollTop + y) * multiplier - y);
        }

        resize(scale, left, top) {
            this.scale = scale;
            this.paper.style.transform = `scale(${scale})`;
            this.stage.style.width = Math.ceil(this.width * scale) + "px";
            this.stage.style.height = Math.ceil(this.height * scale) + "px";
            this.viewport.scrollLeft = left;
            this.viewport.scrollTop = top;
            this.zoomValue.textContent = `${Math.round(scale * 100)}%`;
            this.zoomOut.disabled = !this.items.size || scale <= minZoom;
            this.zoomIn.disabled = !this.items.size || scale >= maxZoom;
            this.fitButton.disabled = !this.items.size;
        }
    };
})();

