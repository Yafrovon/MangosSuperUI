// MangosSuperUI — World Map (worldmap.js)
// Leaflet.js map using extracted minimap tiles with WoW coordinate system.
// Each tile is placed as an L.imageOverlay at its exact grid position.

(function () {
    'use strict';

    // ── WoW tile/coordinate constants ──
    var TILE_PX = 256;
    var TILE_YARDS = 533.33333;

    // Map key → metadata
    var MAP_DEFS = {
        'Azeroth': { folder: 'Azeroth', mapId: 0, label: 'Eastern Kingdoms' },
        'Kalimdor': { folder: 'Kalimdor', mapId: 1, label: 'Kalimdor' }
    };

    // ── State ──
    var map = null;
    var currentMapKey = 'Azeroth';
    var tileOverlays = [];
    var tileIndex = [];
    var spawnLayer = null;

    // ── Init ──
    $(document).ready(function () {
        initMap();
        loadAvailableMaps();
        bindEvents();
    });

    // ══════════════════════════════════════════════════════════
    //  MAP SETUP
    // ══════════════════════════════════════════════════════════

    function initMap() {
        map = L.map('worldmap', {
            crs: L.CRS.Simple,
            minZoom: -4,
            maxZoom: 3,
            zoomSnap: 0.5,
            zoomDelta: 0.5,
            attributionControl: false
        });

        document.getElementById('worldmap').style.background = '#0a0e14';

        spawnLayer = L.layerGroup().addTo(map);

        map.on('mousemove', function (e) {
            var w = latLngToWorld(e.latlng);
            $('#coordX').text(w.x.toFixed(1));
            $('#coordY').text(w.y.toFixed(1));
            var t = worldToTile(w.x, w.y);
            $('#coordTile').text('map' + zeroPad(t.row) + '_' + zeroPad(t.col));
        });

        map.on('click', function (e) {
            openPointPopup(e.latlng);
        });

        switchMap('Azeroth');
    }

    function switchMap(mapKey) {
        currentMapKey = mapKey;
        var def = MAP_DEFS[mapKey];
        if (!def) return;
        map.closePopup();

        $('.wm-map-btn').removeClass('active');
        $('.wm-map-btn').filter(function () {
            return $(this).data('map') === mapKey;
        }).addClass('active');

        $.getJSON('/WorldMap/TileIndex?map=' + encodeURIComponent(def.folder), function (data) {
            tileIndex = (data.tiles || []).map(function (t) { return { row: t[0], col: t[1] }; });
            buildTileOverlays(def.folder);
            fitToTiles();
            refreshSpawns();
        });
    }

    function buildTileOverlays(folder) {
        tileOverlays.forEach(function (ov) { map.removeLayer(ov); });
        tileOverlays = [];

        tileIndex.forEach(function (t) {
            var bounds = L.latLngBounds(
                L.latLng(-(t.col + 1) * TILE_PX, t.row * TILE_PX),
                L.latLng(-t.col * TILE_PX, (t.row + 1) * TILE_PX)
            );

            // Tiles are decoded from the client MPQs on demand (server disk-caches them)
            var url = '/WorldMap/Tile?map=' + encodeURIComponent(folder) + '&row=' + t.row + '&col=' + t.col;

            var overlay = L.imageOverlay(url, bounds, {
                opacity: 1,
                interactive: false
            }).addTo(map);

            tileOverlays.push(overlay);
        });
    }

    function fitToTiles() {
        if (tileIndex.length === 0) return;

        var minRow = 999, maxRow = -1, minCol = 999, maxCol = -1;
        tileIndex.forEach(function (t) {
            if (t.row < minRow) minRow = t.row;
            if (t.row > maxRow) maxRow = t.row;
            if (t.col < minCol) minCol = t.col;
            if (t.col > maxCol) maxCol = t.col;
        });

        var sw = L.latLng(-(maxCol + 1) * TILE_PX, minRow * TILE_PX);
        var ne = L.latLng(-minCol * TILE_PX, (maxRow + 1) * TILE_PX);
        map.fitBounds(L.latLngBounds(sw, ne), { padding: [20, 20] });
    }

    // ══════════════════════════════════════════════════════════
    //  COORDINATE CONVERSION
    // ══════════════════════════════════════════════════════════

    function worldToLatLng(worldX, worldY) {
        var colF = 32 - (worldX / TILE_YARDS);
        var rowF = 32 - (worldY / TILE_YARDS);
        return L.latLng(-colF * TILE_PX, rowF * TILE_PX);
    }

    function latLngToWorld(latlng) {
        var rowF = latlng.lng / TILE_PX;
        var colF = -latlng.lat / TILE_PX;
        return {
            x: (32 - colF) * TILE_YARDS,
            y: (32 - rowF) * TILE_YARDS
        };
    }

    function worldToTile(worldX, worldY) {
        return {
            row: 32 - Math.ceil(worldY / TILE_YARDS),
            col: 32 - Math.ceil(worldX / TILE_YARDS)
        };
    }

    function zeroPad(n) {
        return n < 10 ? '0' + n : '' + n;
    }

    // ══════════════════════════════════════════════════════════
    //  HEIGHT LOOKUP
    // ══════════════════════════════════════════════════════════

    function resolveHeight(mapId, worldX, worldY, callback) {
        $.getJSON('/WorldMap/GetHeight', { map: mapId, x: worldX, y: worldY }, function (data) {
            if (data.z !== null && data.z !== undefined) {
                callback(data.z);
            } else {
                callback(null);
            }
        }).fail(function () {
            callback(null);
        });
    }

    // ══════════════════════════════════════════════════════════
    //  CLICK A POINT — where it is, and a way down into it
    // ══════════════════════════════════════════════════════════

    function openPointPopup(latlng) {
        var w = latLngToWorld(latlng);
        var def = MAP_DEFS[currentMapKey];
        var canExplore = !!exploreUrl(w);

        var $body = $('<div>').html(
            '<div class="wm-popup-title">' + escHtml(def.label || currentMapKey) + '</div>' +
            '<div class="wm-popup-detail">X: ' + w.x.toFixed(1) + ' &nbsp; Y: ' + w.y.toFixed(1) +
            (def.mapId >= 0 ? ' &nbsp; Z: <span class="wm-popup-z">…</span>' : '') + '</div>' +
            (canExplore ? '<div class="wm-popup-actions"><button type="button"><i class="fa-solid fa-horse"></i> Explore in 3D</button></div>' : ''));

        $body.find('button').on('click', function () { window.location.href = exploreUrl(w); });

        L.popup({ maxWidth: 280 }).setLatLng(latlng).setContent($body[0]).openOn(map);

        if (def.mapId >= 0) {
            resolveHeight(def.mapId, w.x, w.y, function (z) {
                $body.find('.wm-popup-z').text(z === null || z === undefined ? 'unknown' : z.toFixed(1));
            });
        }
    }

    // World Editor link for a world position; null when this map has no id or the point is off the grid.
    function exploreUrl(w) {
        var def = MAP_DEFS[currentMapKey];
        if (!def || def.mapId < 0) return null;

        // Same formula as HeightMapService: gridX = floor(32 - worldX / 533.33), gridY from worldY
        var gridX = Math.floor(32 - w.x / TILE_YARDS);
        var gridY = Math.floor(32 - w.y / TILE_YARDS);
        if (gridX < 0 || gridX > 63 || gridY < 0 || gridY > 63) return null;

        return '/WorldEditor?mapId=' + def.mapId + '&gridX=' + gridX + '&gridY=' + gridY +
            '&worldX=' + w.x.toFixed(1) + '&worldY=' + w.y.toFixed(1);
    }

    // ══════════════════════════════════════════════════════════
    //  SPAWN OVERLAY
    // ══════════════════════════════════════════════════════════

    function refreshSpawns() {
        spawnLayer.clearLayers();

        var showCustom = $('#chkShowCustom').is(':checked');
        var showBase = $('#chkShowBase').is(':checked');
        if (!showCustom && !showBase) return;

        var def = MAP_DEFS[currentMapKey];
        if (!def || def.mapId < 0) return;

        var url = '/WorldMap/Spawns?map=' + def.mapId;
        if (showCustom && !showBase) url += '&customOnly=true';

        $.getJSON(url, function (data) {
            (data.spawns || []).forEach(function (s) {
                var isCustom = s.entry >= 900000;
                if (!showCustom && isCustom) return;
                if (!showBase && !isCustom) return;
                addSpawnMarker(s, isCustom);
            });
        });
    }

    function addSpawnMarker(spawn, isCustom) {
        var latlng = worldToLatLng(spawn.x, spawn.y);
        var color = isCustom ? '#3b82c4' : '#6b7280';

        var marker = L.circleMarker(latlng, {
            radius: isCustom ? 5 : 3,
            color: color,
            fillColor: color,
            fillOpacity: 0.8,
            weight: 1
        });

        var popupHtml =
            '<div class="wm-popup-title">' + escHtml(spawn.name || 'Unknown') + '</div>' +
            '<div class="wm-popup-detail">' +
            'Entry: ' + spawn.entry + ' &nbsp;|&nbsp; GUID: ' + spawn.guid + '<br>' +
            'Pos: ' + Number(spawn.x).toFixed(1) + ', ' + Number(spawn.y).toFixed(1) + ', ' + Number(spawn.z).toFixed(1) +
            '</div>';

        if (isCustom) {
            var teleCmd = '.tele ' + Number(spawn.x).toFixed(1) + ' ' + Number(spawn.y).toFixed(1) + ' ' + Number(spawn.z).toFixed(1) + ' ' + MAP_DEFS[currentMapKey].mapId;
            popupHtml +=
                '<div class="wm-popup-actions">' +
                '<button onclick="WM.copyText(\'' + teleCmd.replace(/'/g, "\\'") + '\')">Copy .tele</button>' +
                '<button class="danger" onclick="WM.deleteSpawn(' + spawn.guid + ')">Delete</button>' +
                '</div>';
        }

        marker.bindPopup(popupHtml, { maxWidth: 280 });

        if (isCustom) {
            marker.bindTooltip(escHtml(spawn.name || '?'), {
                className: 'wm-spawn-label custom',
                direction: 'top',
                offset: [0, -6]
            });
        }

        marker.addTo(spawnLayer);
    }

    // ══════════════════════════════════════════════════════════
    //  MAP SELECTOR
    // ══════════════════════════════════════════════════════════

    function loadAvailableMaps() {
        $.getJSON('/WorldMap/AvailableMaps', function (data) {
            var $sel = $('#mapSelector');
            $sel.empty();

            var maps = data.maps || [];
            var priority = ['Azeroth', 'Kalimdor'];

            maps.sort(function (a, b) {
                var ai = priority.indexOf(a.name);
                var bi = priority.indexOf(b.name);
                if (ai >= 0 && bi >= 0) return ai - bi;
                if (ai >= 0) return -1;
                if (bi >= 0) return 1;
                return a.name.localeCompare(b.name);
            });

            var $more = $('<select class="wm-map-btn" title="Dungeons, raids and other maps">')
                .append('<option value="" disabled selected>Dungeons &amp; other maps…</option>')
                .on('change', function () { switchMap(this.value); $(this).addClass('active'); });

            maps.forEach(function (m) {
                if (!MAP_DEFS[m.name]) {
                    MAP_DEFS[m.name] = { folder: m.name, mapId: -1, label: m.name };
                }

                // The two continents are buttons; dungeons, raids and the rest share a list
                if (priority.indexOf(m.name) < 0) {
                    $('<option>').val(m.name).text(MAP_DEFS[m.name].label || m.name).appendTo($more);
                    return;
                }
                var active = m.name === currentMapKey ? ' active' : '';
                $('<button class="wm-map-btn' + active + '">')
                    .data('map', m.name)
                    .text(MAP_DEFS[m.name].label || m.name)
                    .on('click', function () { $more.val(''); switchMap(m.name); })
                    .appendTo($sel);
            });

            if ($more.children().length > 1) $sel.append($more);
        });
    }

    // ══════════════════════════════════════════════════════════
    //  EVENTS
    // ══════════════════════════════════════════════════════════

    function bindEvents() {
        $('#chkShowCustom, #chkShowBase').on('change', refreshSpawns);

        // ── 3D Explore: drag horse onto map to enter World Viewer ──
        initExploreButton();
    }

    // ══════════════════════════════════════════════════════════
    //  3D EXPLORE — drag horse onto map to enter World Viewer
    // ══════════════════════════════════════════════════════════

    function initExploreButton() {
        var mapContainer = document.getElementById('worldmap');
        if (!mapContainer) return;

        // Create the horse button
        var btn = document.createElement('div');
        btn.id = 'exploreBtn';
        btn.innerHTML = '<i class="fa-solid fa-horse"></i><span style="font-size:12.5px;font-weight:600;">Drag me onto the map to explore in 3D</span>';
        btn.style.cssText =
            'position:absolute;bottom:12px;right:12px;z-index:1000;' +
            'height:40px;padding:0 14px;gap:10px;border-radius:8px;' +
            'background:rgba(20,24,32,0.92);border:1px solid rgba(255,255,255,0.15);' +
            'color:#e8a840;font-size:18px;' +
            'display:flex;align-items:center;justify-content:center;' +
            'cursor:grab;user-select:none;transition:transform 0.15s, box-shadow 0.15s;';
        mapContainer.appendChild(btn);
        L.DomEvent.disableClickPropagation(btn); // a click on the horse is not a click on the map

        // Tooltip label (shown during drag)
        var label = document.createElement('div');
        label.id = 'exploreLabel';
        label.textContent = 'Drop to explore in 3D';
        label.style.cssText =
            'position:fixed;z-index:10001;pointer-events:none;display:none;' +
            'background:rgba(20,24,32,0.95);color:#e8a840;' +
            'padding:4px 10px;border-radius:6px;font-size:12px;font-weight:600;' +
            'white-space:nowrap;border:1px solid rgba(232,168,64,0.3);';
        document.body.appendChild(label);

        // Ghost icon that follows the cursor during drag
        var ghost = document.createElement('div');
        ghost.innerHTML = '<i class="fa-solid fa-horse"></i>';
        ghost.style.cssText =
            'position:fixed;z-index:10000;pointer-events:none;display:none;' +
            'width:36px;height:36px;border-radius:50%;' +
            'background:rgba(232,168,64,0.9);color:#1a1e28;font-size:18px;' +
            'display:none;align-items:center;justify-content:center;' +
            'box-shadow:0 2px 12px rgba(232,168,64,0.5);';
        document.body.appendChild(ghost);

        var dragging = false;
        var startX, startY;
        var DRAG_THRESHOLD = 6;
        var dragStarted = false;

        btn.addEventListener('pointerdown', function (e) {
            e.preventDefault();
            e.stopPropagation();
            dragging = true;
            dragStarted = false;
            startX = e.clientX;
            startY = e.clientY;
            btn.style.cursor = 'grabbing';
            btn.setPointerCapture(e.pointerId);
        });

        btn.addEventListener('pointermove', function (e) {
            if (!dragging) return;
            e.preventDefault();
            e.stopPropagation();

            var dx = e.clientX - startX;
            var dy = e.clientY - startY;

            if (!dragStarted && Math.sqrt(dx * dx + dy * dy) < DRAG_THRESHOLD) return;

            if (!dragStarted) {
                dragStarted = true;
                ghost.style.display = 'flex';
                label.style.display = 'block';
                btn.style.opacity = '0.3';
            }

            ghost.style.left = (e.clientX - 18) + 'px';
            ghost.style.top = (e.clientY - 18) + 'px';
            label.style.left = (e.clientX + 24) + 'px';
            label.style.top = (e.clientY - 12) + 'px';

            // Check if cursor is over the map
            var mapRect = mapContainer.getBoundingClientRect();
            var overMap = e.clientX >= mapRect.left && e.clientX <= mapRect.right &&
                e.clientY >= mapRect.top && e.clientY <= mapRect.bottom;

            if (overMap) {
                ghost.style.background = 'rgba(232,168,64,0.9)';
                ghost.style.boxShadow = '0 2px 16px rgba(232,168,64,0.6)';
                label.textContent = 'Drop to explore in 3D';
            } else {
                ghost.style.background = 'rgba(120,120,120,0.7)';
                ghost.style.boxShadow = '0 2px 8px rgba(0,0,0,0.3)';
                label.textContent = 'Drag onto map';
            }
        });

        btn.addEventListener('pointerup', function (e) {
            if (!dragging) return;
            dragging = false;
            btn.style.cursor = 'grab';
            btn.style.opacity = '1';
            ghost.style.display = 'none';
            label.style.display = 'none';
            btn.releasePointerCapture(e.pointerId);

            if (!dragStarted) return;

            // Check if dropped on the map
            var mapRect = mapContainer.getBoundingClientRect();
            var overMap = e.clientX >= mapRect.left && e.clientX <= mapRect.right &&
                e.clientY >= mapRect.top && e.clientY <= mapRect.bottom;

            if (!overMap) return;

            // Convert pixel position to Leaflet latlng to WoW world coords
            var containerPoint = L.point(
                e.clientX - mapRect.left,
                e.clientY - mapRect.top
            );
            var latlng = map.containerPointToLatLng(containerPoint);
            var url = exploreUrl(latLngToWorld(latlng));
            if (url) window.location.href = url;
            else alert('This spot cannot be opened in 3D');
        });

        // Cancel on pointer leave without release
        btn.addEventListener('pointercancel', function () {
            dragging = false;
            dragStarted = false;
            btn.style.cursor = 'grab';
            btn.style.opacity = '1';
            ghost.style.display = 'none';
            label.style.display = 'none';
        });
    }

    // ══════════════════════════════════════════════════════════
    //  GLOBALS
    // ══════════════════════════════════════════════════════════

    window.WM = {
        copyText: function (text) {
            navigator.clipboard.writeText(text).then(function () {
                alert('Copied: ' + text);
            });
        },
        deleteSpawn: function (guid) {
            if (!confirm('Delete spawn GUID ' + guid + '?')) return;
            $.ajax({
                url: '/WorldMap/DeleteSpawn?guid=' + guid,
                method: 'DELETE',
                success: function (res) {
                    if (res.success) refreshSpawns();
                    else alert('Delete failed');
                }
            });
        }
    };

    function escHtml(s) {
        if (!s) return '';
        return s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }

})();