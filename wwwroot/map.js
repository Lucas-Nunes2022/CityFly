window.cityFlyMap = (() => {
    const instances = new Map();

    function stripFocus(root) {
        if (!root) return;
        root.setAttribute("tabindex", "-1");
        root.querySelectorAll("a, button, input, select, [tabindex]").forEach(el => {
            el.setAttribute("tabindex", "-1");
        });
    }

    function escapeHtml(text) {
        return String(text ?? "")
            .replaceAll("&", "&amp;")
            .replaceAll("<", "&lt;")
            .replaceAll(">", "&gt;")
            .replaceAll('"', "&quot;");
    }

    function createAircraftIcon(item) {
        const cls = item.status === "overhead" ? "cf-pin-overhead"
            : item.status === "approaching" ? "cf-pin-approaching"
            : "cf-pin-passed";
        const angle = typeof item.heading === "number" && !item.rotorcraft ? item.heading : 0;
        const transform = angle ? ` style="transform:rotate(${Math.round(angle)}deg)"` : "";
        const svg = item.rotorcraft
            ? `<svg viewBox="0 0 24 24" width="14" height="14" fill="currentColor" focusable="false"><circle cx="12" cy="12" r="4"/><path d="M3 12h18M12 3v18" stroke="currentColor" stroke-width="2.2" stroke-linecap="round"/></svg>`
            : `<svg viewBox="0 0 24 24" width="14" height="14" fill="currentColor" focusable="false"${transform}><path d="M21 16v-2l-8-5V3.5a1.5 1.5 0 0 0-3 0V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5l8 2.5z"/></svg>`;
        return L.divIcon({
            className: `cf-pin ${cls}`,
            html: `<span class="cf-pin-glyph">${svg}</span>`,
            iconSize: [26, 26],
            iconAnchor: [13, 13],
            popupAnchor: [0, -13]
        });
    }

    function render(elementId, data) {
        const wrapper = document.getElementById(elementId + "-wrap");
        const container = document.getElementById(elementId);
        if (!container) return;

        if (typeof L === "undefined") {
            if (wrapper) wrapper.hidden = true;
            return;
        }
        if (wrapper) wrapper.hidden = false;

        let state = instances.get(elementId);
        if (state && state.container !== container) {
            state.map.remove();
            instances.delete(elementId);
            state = null;
        }

        if (!state) {
            const map = L.map(container, {
                keyboard: false,
                scrollWheelZoom: false,
                attributionControl: true
            });
            L.tileLayer("https://tile.openstreetmap.org/{z}/{x}/{y}.png", {
                maxZoom: 18,
                attribution: '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener noreferrer">OpenStreetMap</a>'
            }).addTo(map);
            const areaLayer = L.layerGroup().addTo(map);
            const flightsLayer = L.layerGroup().addTo(map);
            state = { container, map, areaLayer, flightsLayer, viewKey: null };
            instances.set(elementId, state);
            map.on("popupopen", () => stripFocus(container));
        }

        const { map, areaLayer, flightsLayer } = state;

        if (state.viewKey !== data.viewKey) {
            state.viewKey = data.viewKey;
            areaLayer.clearLayers();
            let fitBounds = null;

            if (data.addressPoint) {
                const center = [data.addressPoint.lat, data.addressPoint.lon];
                const circle = L.circle(center, {
                    radius: 500,
                    color: "#134d96",
                    weight: 2,
                    dashArray: "6 5",
                    fillColor: "#2e79d4",
                    fillOpacity: 0.1,
                    interactive: false
                }).addTo(areaLayer);
                L.circleMarker(center, {
                    radius: 6,
                    color: "#ffffff",
                    weight: 2,
                    fillColor: "#b82d2d",
                    fillOpacity: 1,
                    interactive: false
                }).addTo(areaLayer);
                fitBounds = circle.getBounds();
            } else if (data.polygons && data.polygons.length > 0) {
                const group = L.featureGroup();
                for (const poly of data.polygons) {
                    const rings = poly.map(ring => ring.map(p => [p.lat, p.lon]));
                    L.polygon(rings, {
                        color: "#134d96",
                        weight: 2,
                        dashArray: "6 5",
                        fillColor: "#2e79d4",
                        fillOpacity: 0.08,
                        interactive: false
                    }).addTo(group);
                }
                group.addTo(areaLayer);
                fitBounds = group.getBounds();
            } else if (data.center) {
                const circle = L.circle([data.center.lat, data.center.lon], {
                    radius: 10000,
                    color: "#134d96",
                    weight: 2,
                    dashArray: "6 5",
                    fillColor: "#2e79d4",
                    fillOpacity: 0.08,
                    interactive: false
                }).addTo(areaLayer);
                fitBounds = circle.getBounds();
            }

            if (fitBounds && fitBounds.isValid()) {
                map.fitBounds(fitBounds, { padding: [24, 24], maxZoom: data.addressPoint ? 15 : 13 });
            } else if (data.center) {
                map.setView([data.center.lat, data.center.lon], 11);
            }
        }

        flightsLayer.clearLayers();
        for (const item of data.flights || []) {
            if (item.path && item.path.length > 1) {
                L.polyline(item.path.map(p => [p.lat, p.lon]), {
                    color: item.status === "approaching" ? "#b46509" : "#4b6584",
                    weight: 2,
                    dashArray: item.status === "approaching" ? "5 5" : null,
                    opacity: 0.75,
                    interactive: false
                }).addTo(flightsLayer);
            }

            const marker = L.marker([item.lat, item.lon], {
                icon: createAircraftIcon(item),
                keyboard: false
            });

            const lines = [`<strong>${escapeHtml(item.name)}</strong>`];
            if (item.model) lines.push(escapeHtml(item.model));
            if (item.meta) lines.push(`<span class="cf-popup-meta">${escapeHtml(item.meta)}</span>`);
            marker.bindPopup(lines.join("<br>"));
            marker.addTo(flightsLayer);
        }

        map.invalidateSize();
        stripFocus(container);
    }

    function destroy(elementId) {
        const state = instances.get(elementId);
        if (!state) return;
        state.map.remove();
        instances.delete(elementId);
    }

    return { render, destroy };
})();
