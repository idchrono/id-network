'use strict';
'require view';
'require form';
'require rpc';
'require ui';

// Native LuCI service page (spec #380, Approach §4/§5): the UCI lifecycle options (enabled / web_host)
// through rpcd with a root-only ACL. UCI owns ONLY the lifecycle — the profile, transport and rules
// table keep their own stores and are administered in the SPA (the deep pages). The optional first-boot
// join is consumed once by install-service and scrubbed, so it is not edited here.

var callRestart = rpc.declare({ object: 'idnet', method: 'restart', expect: {} });

return view.extend({
	render: function() {
		var m, s, o;

		m = new form.Map('idnet', _('idnet Service'),
			_('UCI owns only the service lifecycle. The profile, exit target and rules table live in the client’s own stores — administer them in the Advanced UI (the embedded SPA).'));

		s = m.section(form.NamedSection, 'main', 'idnet');
		s.anonymous = true;
		s.addremove = false;

		o = s.option(form.Flag, 'enabled', _('Enable service'), _('Start the idnet client at boot (procd).'));
		o.default = '1';

		o = s.option(form.Value, 'web_host', _('Web UI bind address'),
			_('The LAN address the SPA/API binds on for LuCI (e.g. 192.168.1.1). Empty = loopback only. The per-run token still guards every request.'));
		o.optional = true;
		o.placeholder = '192.168.1.1';

		return m.render().then(function(mapNode) {
			var restartBtn = E('button', { 'class': 'btn cbi-button-action', 'click': ui.createHandlerFn(this, function() {
				return callRestart().then(function() {
					ui.addNotification(null, E('p', _('Service restart requested')));
				});
			}) }, _('Restart service'));

			return E('div', {}, [ mapNode, E('div', { 'class': 'cbi-page-actions' }, [ restartBtn ]) ]);
		}.bind(this));
	}
});
