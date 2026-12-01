// Runs in the built-in macOS JXA runtime. Only AppKit can produce close/stop messages.
ObjC.import('Cocoa');
ObjC.import('WebKit');
let app, win, web, delegate, input, pending = '', asking = false, exiting = false;
function send(value) {
  $.NSFileHandle.fileHandleWithStandardOutput.writeData($(value + '\n').dataUsingEncoding($.NSUTF8StringEncoding));
}
function requestClose() { if (!asking) { asking = true; send('close'); } }
function finish() { exiting = true; app.terminate(null); }
function command(line) {
  if (line === 'closed') { finish(); return; }
  if (line === 'focus') { app.activateIgnoringOtherApps(true); win.makeKeyAndOrderFront(null); return; }
  if (line.startsWith('error ')) {
    win.title = 'Orchestra';
    const alert = $.NSAlert.alloc.init; alert.messageText = 'Could not confirm shutdown'; alert.informativeText = line.slice(6);
    alert.addButtonWithTitle('OK'); alert.runModal; asking = false; return;
  }
  if (!line.startsWith('prompt ') || !asking) return;
  const offer = JSON.parse(line.slice(7)), alert = $.NSAlert.alloc.init;
  win.title = 'Orchestra';
  alert.messageText = 'Close this window?';
  alert.informativeText = 'Disconnect closes only this window.\n\n' + offer.Detail;
  alert.addButtonWithTitle('Disconnect');
  alert.addButtonWithTitle('Stop Orchestra and close').enabled = offer.CanStop;
  alert.addButtonWithTitle('Cancel').keyEquivalent = '\u001b';
  const result = alert.runModal;
  if (result === $.NSAlertFirstButtonReturn) { send('disconnect'); finish(); }
  else if (result === $.NSAlertSecondButtonReturn && offer.CanStop) { win.title = 'Stopping Orchestra…'; send('stop'); }
  else { asking = false; send('cancel'); }
}
ObjC.registerSubclass({ name: 'OrchestraWindowDelegate', protocols: ['NSWindowDelegate', 'NSApplicationDelegate', 'WKUIDelegate'], methods: {
  'windowShouldClose:': { types: ['bool', ['id']], implementation: function () { if (!exiting) requestClose(); return exiting; } },
  'applicationShouldTerminate:': { types: ['unsigned long', ['id']], implementation: function () { if (!exiting) requestClose(); return exiting ? 1 : 0; } },
  'webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:': { types: ['id', ['id','id','id','id']], implementation: function (_, config, action) {
    const url = action.request.URL;
    if (action.navigationType === $.WKNavigationTypeLinkActivated && ['http','https'].includes(ObjC.unwrap(url.scheme))) $.NSWorkspace.sharedWorkspace.openURL(url);
    return null;
  } },
  'controllerData:': { types: ['void', ['id']], implementation: function () {
    const data = input.availableData;
    if (!data.length) { finish(); return; }
    pending += ObjC.unwrap($.NSString.alloc.initWithDataEncoding(data, $.NSUTF8StringEncoding));
    let end;
    while ((end = pending.indexOf('\n')) >= 0) { const line = pending.slice(0, end).trimEnd(); pending = pending.slice(end + 1); command(line); }
    if (!exiting) input.waitForDataInBackgroundAndNotify;
  } }
} });
function run(argv) {
  app = $.NSApplication.sharedApplication;
  app.setActivationPolicy($.NSApplicationActivationPolicyRegular);
  delegate = $.OrchestraWindowDelegate.alloc.init; app.delegate = delegate;
  const bounds = $.NSMakeRect(0, 0, 1200, 800);
  win = $.NSWindow.alloc.initWithContentRectStyleMaskBackingDefer(bounds, 15, $.NSBackingStoreBuffered, false);
  win.title = 'Orchestra'; win.delegate = delegate; win.releasedWhenClosed = false;
  web = $.WKWebView.alloc.initWithFrameConfiguration(bounds, $.WKWebViewConfiguration.alloc.init);
  web.UIDelegate = delegate; win.contentView = web;
  app.applicationIconImage = $.NSImage.alloc.initWithContentsOfFile(argv[2]);
  input = $.NSFileHandle.fileHandleWithStandardInput;
  $.NSNotificationCenter.defaultCenter.addObserverSelectorNameObject(delegate, 'controllerData:', $.NSFileHandleDataAvailableNotification, input);
  input.waitForDataInBackgroundAndNotify;
  if (argv[3]) {
    const file = $.NSURL.URLWithString(argv[3]); web.loadFileURLAllowingReadAccessToURL(file, file);
  } else web.loadRequest($.NSURLRequest.requestWithURL($.NSURL.URLWithString(argv[0])));
  win.center; win.makeKeyAndOrderFront(null); app.activateIgnoringOtherApps(true);
  send('ready'); app.run;
}
