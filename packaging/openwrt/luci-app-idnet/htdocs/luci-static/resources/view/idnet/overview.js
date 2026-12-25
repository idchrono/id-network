'use strict';
'require view';
'require rpc';
'require ui';
'require poll';

// Native LuCI overview (spec #380, Approach §5): live state from the client's /api/state and
// Connect/Disconnect through /api/connect + /api/disconnect, with the same Bearer token the SPA uses.
// The token is read through a ROOT-ONLY rpcd ACL (the idnet plugin) — never exposed to a non-root
// session. The deep pages (rules/logs/diagnostics) embed the existing SPA; there is no second rules UI.

var callToken = rpc.declare({ object: 'idnet', method: 'token', expect: {} });

function apiBase(t) {
	return 'http://' + (t.web_host || '127.0.0.1') + ':8788';
}

function apiFetch(base, token, path, method, body) {
	var opts = { method: method || 'GET', headers: { 'Authorization': 'Bearer ' + token } };
	if (body !== undefined) {
		opts.headers['Content-Type'] = 'application/json';
		opts.body = JSON.stringify(body);
	}
	return fetch(base + path, opts).then(function(r) { return r.json().then(function(j) { return { status: r.status, json: j }; }); });
}

// The state frame carries the active gateway as a node id (activeGateway) plus the known gateways
// (gateways[]: {nodeId, name, …}) — resolve the display name from the list, falling back to the id.
function gatewayLabel(s) {
	if (!s.activeGateway) { return '—'; }
	var gws = s.gateways || [];
	for (var i = 0; i < gws.length; i++) {
		if (gws[i] && gws[i].nodeId === s.activeGateway) { return gws[i].name || s.activeGateway; }
	}
	return s.activeGateway;
}

return view.extend({
	load: function() {
		return callToken().then(function(t) {
			return apiFetch(apiBase(t), t.token, '/api/state').then(function(res) {
				return { token: t.token, base: apiBase(t), state: res.json };
			});
		});
	},

	render: function(data) {
		var s = data.state || {};
		var rows = [
			[_('State'), s.state || 'idle'],
			[_('Profile'), s.profile || '—'],
			[_('Overlay IP'), s.overlayIp || '—'],
			[_('Gateway'), gatewayLabel(s)],
			[_('Leak guard'), s.leakGuard ? _('active') : _('off')]
		];

		var table = E('table', { 'class': 'table' }, rows.map(function(r) {
			return E('tr', {}, [ E('td', { 'width': '30%' }, r[0]), E('td', {}, String(r[1])) ]);
		}));

		// Live refresh (spec #464): re-read /api/state and rewrite the five value cells in place — never a
		// re-render, so the page keeps its DOM and the poll registered below stays the only one. Connect and
		// Disconnect call this right after their request, so the table reads the new state as soon as the
		// button re-enables (/api/connect answers before the session is up: usually 'connecting').
		function refresh() {
			return apiFetch(data.base, data.token, '/api/state').then(function(res) {
				s = res.json || {};
				var cells = table.querySelectorAll('td');
				var vals = [s.state || 'idle', s.profile || '—', s.overlayIp || '—', gatewayLabel(s), s.leakGuard ? _('active') : _('off')];
				for (var i = 0; i < vals.length; i++) { cells[i * 2 + 1].textContent = String(vals[i]); }
			});
		}

		var connectBtn = E('button', { 'class': 'btn cbi-button-positive', 'click': ui.createHandlerFn(this, function() {
			return apiFetch(data.base, data.token, '/api/connect', 'POST', {}).then(function(res) {
				ui.addNotification(null, E('p', res.json && res.json.error ? res.json.error : _('Connect requested')));
				return refresh();
			});
		}) }, _('Connect'));

		var disconnectBtn = E('button', { 'class': 'btn cbi-button-negative', 'click': ui.createHandlerFn(this, function() {
			return apiFetch(data.base, data.token, '/api/disconnect', 'POST').then(function() {
				ui.addNotification(null, E('p', _('Disconnect requested')));
				return refresh();
			});
		}) }, _('Disconnect'));

		var node = E('div', {}, [
			E('h2', {}, _('idnet Mesh — Overview')),
			table,
			E('div', { 'class': 'cbi-page-actions' }, [ connectBtn, ' ', disconnectBtn ])
		]);

		// The poll is registered once per page load (render() runs once): the SPA uses SSE, a 5 s poll is
		// enough for the native page, and it is the same refresh() the two buttons call.
		poll.add(refresh, 5);

		return node;
	},

	handleSaveApply: null,
	handleSave: null,
	handleReset: null
});
