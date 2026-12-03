/*
 * Download widget: picks the build for the visitor's computer and offers every other build in a
 * menu. A Mac gets a one-line Terminal install instead of a file. Each .downloads[data-download]
 * block keeps its plain links as the fallback (no script, phones); data-os="win|mac|linux" pins
 * the OS on the per-OS pages. The build list must match the release asset names.
 */
(function () {
	'use strict';

	var BASE = 'https://github.com/roe69/roesnip/releases/latest/download/';
	var OS_LABEL = { win: 'Windows', mac: 'macOS', linux: 'Linux' };
	var BUILDS = [
		{ v: 'win', os: 'win', name: 'x64', ext: '.exe', label: 'Windows', file: 'RoeSnip.exe' },
		{ v: 'win-arm', os: 'win', name: 'ARM64', ext: '.exe', label: 'Windows ARM64', file: 'RoeSnipApp-win-arm64.exe' },
		{ v: 'mac-arm', os: 'mac', name: 'Apple Silicon', ext: 'Terminal', label: 'macOS Apple Silicon', file: 'RoeSnip-osx-arm64.dmg' },
		{ v: 'mac', os: 'mac', name: 'Intel', ext: 'Terminal', label: 'macOS Intel', file: 'RoeSnip-osx-x64.dmg' },
		{ v: 'linux', os: 'linux', name: 'x64', ext: '.AppImage', label: 'Linux', file: 'RoeSnip-linux-x64.AppImage' },
		{ v: 'linux-arm', os: 'linux', name: 'ARM64', ext: '.AppImage', label: 'Linux ARM64', file: 'RoeSnip-linux-arm64.AppImage' },
	];

	var ua = navigator.userAgent || '';
	// A phone is never the computer RoeSnip goes on: keep the plain links there.
	if (/Android|iPhone|iPad|iPod/.test(ua)) return;

	function build(v) {
		for (var i = 0; i < BUILDS.length; i++) if (BUILDS[i].v === v) return BUILDS[i];
		return BUILDS[0];
	}

	function detectOS() {
		var hinted = navigator.userAgentData && navigator.userAgentData.platform;
		if (hinted) {
			var p = hinted.toLowerCase();
			if (p.indexOf('mac') >= 0) return 'mac';
			if (p.indexOf('win') >= 0) return 'win';
			if (p.indexOf('linux') >= 0 || p.indexOf('chrome os') >= 0) return 'linux';
		}
		if (/Mac/.test(ua)) return 'mac';
		if (/Linux|X11|CrOS/.test(ua)) return 'linux';
		return 'win';
	}

	// 'arm', 'x86' or null. A macOS user agent never says arm, so the GPU name decides there.
	function detectArch() {
		if (/aarch64|arm64|armv[78]/i.test(ua)) return 'arm';
		try {
			var gl = document.createElement('canvas').getContext('webgl');
			if (gl) {
				var r = String(gl.getParameter(gl.RENDERER) || '').toLowerCase();
				if (!r || r === 'mozilla' || r.indexOf('webkit') >= 0) {
					var ext = gl.getExtension('WEBGL_debug_renderer_info');
					if (ext) r = String(gl.getParameter(ext.UNMASKED_RENDERER_WEBGL) || '').toLowerCase();
				}
				if (/intel|amd|radeon|nvidia|geforce/.test(r)) return 'x86';
				if (/apple/.test(r)) return 'arm';
			}
		} catch (e) {}
		return null;
	}

	function slug(os, arm) {
		return os + (arm ? '-arm' : '');
	}

	// Download the .dmg, clear the quarantine flag, copy the app into Applications and open it.
	// One && chain so a failed step stops the rest; curl -f so an error page is not saved as the .dmg.
	function macCommand(b) {
		return [
			'curl -fL -o /tmp/RoeSnip.dmg ' + BASE + b.file,
			'xattr -cr /tmp/RoeSnip.dmg',
			'hdiutil attach /tmp/RoeSnip.dmg -mountpoint /tmp/RoeSnipMount -nobrowse -quiet',
			'cp -R /tmp/RoeSnipMount/RoeSnip.app /Applications/',
			'hdiutil detach /tmp/RoeSnipMount -quiet',
			'xattr -cr /Applications/RoeSnip.app',
			'rm /tmp/RoeSnip.dmg',
			'open /Applications/RoeSnip.app',
		].join(' && ');
	}

	function el(tag, cls, text) {
		var n = document.createElement(tag);
		if (cls) n.className = cls;
		if (text != null) n.textContent = text;
		return n;
	}

	function icon(id, cls) {
		var NS = 'http://www.w3.org/2000/svg';
		var svg = document.createElementNS(NS, 'svg');
		svg.setAttribute('class', cls || 'dl-icon');
		svg.setAttribute('aria-hidden', 'true');
		var use = document.createElementNS(NS, 'use');
		use.setAttribute('href', ICONS + '#' + id);
		svg.appendChild(use);
		return svg;
	}

	// os-icons.svg sits beside this script, whatever page includes it.
	var ICONS = (document.currentScript ? document.currentScript.src : '').replace(/download\.js.*$/, 'os-icons.svg');

	function mount(host, detected) {
		var pinned = host.getAttribute('data-os');
		var value = detected;
		if (pinned && build(detected).os !== pinned) value = pinned === 'mac' ? 'mac-arm' : pinned;

		var root = el('div', 'dl');
		var row = el('div', 'dl-row');
		var main = el('a', 'btn primary dl-main');
		var mainTitle = el('span');
		var mainNote = el('small');
		main.appendChild(mainTitle);
		main.appendChild(mainNote);

		var picker = el('div', 'dl-picker');
		var trigger = el('button', 'btn dl-trigger');
		trigger.type = 'button';
		trigger.setAttribute('aria-haspopup', 'listbox');
		var menu = el('div', 'dl-menu');
		menu.setAttribute('role', 'listbox');
		menu.setAttribute('aria-label', 'Download for another computer');
		menu.hidden = true;
		picker.appendChild(trigger);
		picker.appendChild(menu);
		row.appendChild(main);
		row.appendChild(picker);

		var mac = el('div', 'dl-mac');
		var box = el('div', 'dl-cmd');
		var code = el('code');
		var copy = el('button', 'btn primary dl-copy');
		copy.type = 'button';
		copy.setAttribute('aria-label', 'Copy the install command');
		var copyLabel = el('span', null, 'Copy');
		copy.appendChild(icon('copy'));
		copy.appendChild(copyLabel);
		box.appendChild(code);
		box.appendChild(copy);
		var hint = el('p', 'note', 'Open Terminal (Cmd+Space, type Terminal), paste, press Return. RoeSnip is installed and opened. ');
		var dmg = el('a', null, 'Or download the .dmg');
		hint.appendChild(dmg);
		hint.appendChild(document.createTextNode('.'));
		mac.appendChild(box);
		mac.appendChild(hint);

		root.appendChild(row);
		root.appendChild(mac);

		var rows = [];
		['win', 'mac', 'linux'].forEach(function (os) {
			var group = el('div', 'dl-group');
			group.setAttribute('role', 'group');
			group.setAttribute('aria-label', OS_LABEL[os]);
			var head = el('div', 'dl-group-head');
			head.appendChild(icon(os));
			head.appendChild(document.createTextNode(OS_LABEL[os]));
			group.appendChild(head);
			BUILDS.forEach(function (b) {
				if (b.os !== os) return;
				var r = el('button', 'dl-option');
				r.type = 'button';
				r.setAttribute('role', 'option');
				r.appendChild(icon('check', 'dl-icon dl-tick'));
				r.appendChild(el('span', 'dl-option-name', b.name));
				var tag = el('span', 'dl-this', os === 'mac' ? 'This Mac' : 'This PC');
				r.appendChild(tag);
				r.appendChild(el('span', 'dl-ext', b.ext));
				r.addEventListener('click', function () {
					value = b.v;
					render();
					close(true);
				});
				rows.push({ b: b, node: r, tag: tag });
				group.appendChild(r);
			});
			menu.appendChild(group);
		});

		function render() {
			var b = build(value);
			var isMac = b.os === 'mac';
			main.hidden = isMac;
			mac.hidden = !isMac;
			main.href = BASE + b.file;
			mainTitle.textContent = 'Download for ' + b.label;
			mainNote.textContent = b.file;
			code.textContent = isMac ? macCommand(b) : '';
			dmg.href = BASE + b.file;
			trigger.textContent = '';
			trigger.appendChild(icon(b.os));
			trigger.appendChild(el('span', null, isMac ? 'Install on ' + b.label : b.label));
			trigger.appendChild(icon('chevron', 'dl-icon dl-chevron'));
			trigger.setAttribute('aria-label', 'Chosen build: ' + b.label + '. Pick another computer');
			rows.forEach(function (r) {
				var on = r.b.v === value;
				r.node.setAttribute('aria-selected', on ? 'true' : 'false');
				r.node.classList.toggle('on', on);
				r.tag.hidden = r.b.v !== detected;
			});
		}

		function open() {
			menu.hidden = false;
			trigger.setAttribute('aria-expanded', 'true');
			for (var i = 0; i < rows.length; i++) if (rows[i].b.v === value) rows[i].node.focus();
		}

		function close(refocus) {
			menu.hidden = true;
			trigger.setAttribute('aria-expanded', 'false');
			if (refocus) trigger.focus();
		}

		trigger.addEventListener('click', function () {
			if (menu.hidden) open();
			else close(false);
		});
		document.addEventListener('pointerdown', function (e) {
			if (!menu.hidden && !picker.contains(e.target)) close(false);
		}, true);
		picker.addEventListener('keydown', function (e) {
			if (menu.hidden) return;
			var at = -1;
			for (var i = 0; i < rows.length; i++) if (rows[i].node === document.activeElement) at = i;
			if (e.key === 'Escape') {
				e.preventDefault();
				close(true);
			} else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
				e.preventDefault();
				rows[(at + (e.key === 'ArrowDown' ? 1 : -1) + rows.length) % rows.length].node.focus();
			}
		});

		var resetTimer = 0;
		copy.addEventListener('click', function () {
			var text = code.textContent;
			var done = function (label) {
				copyLabel.textContent = label;
				clearTimeout(resetTimer);
				resetTimer = setTimeout(function () { copyLabel.textContent = 'Copy'; }, 2000);
			};
			// Copy blocked (old browser, permissions): select the command so Cmd+C takes it.
			var select = function () {
				var range = document.createRange();
				range.selectNodeContents(code);
				var sel = window.getSelection();
				sel.removeAllRanges();
				sel.addRange(range);
				done('Selected');
			};
			if (navigator.clipboard && navigator.clipboard.writeText) {
				navigator.clipboard.writeText(text).then(function () { done('Copied'); }, select);
			} else {
				select();
			}
		});

		render();
		host.textContent = '';
		host.appendChild(root);
		host.classList.add('dl-ready');
		return {
			setDetected: function (v) {
				// Only follow a late answer while the visitor has not picked anything else.
				if (value !== detected) return;
				var keep = pinned && build(v).os !== pinned;
				detected = v;
				if (!keep) value = v;
				render();
			},
		};
	}

	var os = detectOS();
	var arch = detectArch();
	// Undetectable Mac: most Macs sold since late 2020 are Apple Silicon.
	var arm = arch ? arch === 'arm' : os === 'mac';
	var widgets = [];
	var hosts = document.querySelectorAll('.downloads[data-download]');
	for (var i = 0; i < hosts.length; i++) widgets.push(mount(hosts[i], slug(os, arm)));

	// Chromium can still say the architecture a moment later.
	if (!arch && navigator.userAgentData && navigator.userAgentData.getHighEntropyValues) {
		navigator.userAgentData.getHighEntropyValues(['architecture']).then(function (d) {
			var v = slug(os, d.architecture === 'arm');
			widgets.forEach(function (w) { w.setDetected(v); });
		}, function () {});
	}
})();
