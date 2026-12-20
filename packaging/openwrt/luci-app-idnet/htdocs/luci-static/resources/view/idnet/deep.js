'use strict';
'require view';
'require rpc';

// Deep pages (spec #380, Approach §5): rules, logs and diagnostics render the EXISTING client SPA in an
// iframe — one UI logic, no second rules UI outside @idnet/ui. The SPA is served by the client's own web
// plane on web_host:8788; the token (read through the root-only rpcd ACL) rides the ?token= boot path the
// SPA already understands. The client's CORS allowlist admits the router's own LuCI origin for the native
// pages; the iframe is same-origin to the SPA itself.

var callToken = rpc.declare({ object: 'idnet', method: 'token', expect: {} });

return view.extend({
	load: function() {
		return callToken();
	},

	render: function(t) {
		var host = t.web_host || '127.0.0.1';
		var src = 'http://' + host + ':8788/?token=' + encodeURIComponent(t.token || '');

		return E('div', {}, [
			E('h2', {}, _('idnet Mesh — Advanced UI')),
			E('p', {}, _('Rules, logs and diagnostics are the client’s own web UI (embedded below).')),
			E('iframe', {
				'src': src,
				'style': 'width:100%; height:80vh; border:1px solid #ddd; border-radius:4px;'
			})
		]);
	},

	handleSaveApply: null,
	handleSave: null,
	handleReset: null
});
