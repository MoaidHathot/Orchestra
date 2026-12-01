"""Orchestra's GTK desktop window. The private control stream is not exposed to WebKit."""
import sys
import threading
from urllib.parse import urlsplit

import gi
gi.require_version('Gtk', '3.0')
gi.require_version('WebKit2', '4.1')
from gi.repository import Gio, GLib, Gtk, WebKit2


def main(url, storage, icon):
    state = {'asking': False}
    window = Gtk.Window(title='Orchestra')
    window.set_default_size(1200, 800)
    window.set_icon_from_file(icon)
    manager = WebKit2.WebsiteDataManager(base_data_directory=storage, base_cache_directory=storage + '/cache')
    view = WebKit2.WebView.new_with_context(WebKit2.WebContext.new_with_website_data_manager(manager))

    def policy(_, decision, kind):
        if kind == WebKit2.PolicyDecisionType.NEW_WINDOW_ACTION:
            action = decision.get_navigation_action()
            address = action.get_request().get_uri()
            if action.is_user_gesture() and urlsplit(address).scheme in ('http', 'https'):
                Gio.AppInfo.launch_default_for_uri(address, None)
            decision.ignore()
            return True
        return False

    def closing(*_):
        if not state['asking']:
            state['asking'] = True
            print('close', flush=True)
        return True  # Veto delete-event until the user actually chooses.

    def controller(line):
        if line == 'closed':
            window.destroy()
        elif line == 'focus':
            window.present()
        elif line.startswith('prompt ') and state['asking']:
            status = line[7:]
            dialog = Gtk.MessageDialog(transient_for=window, modal=True, message_type=Gtk.MessageType.QUESTION,
                                       buttons=Gtk.ButtonsType.NONE, text='Close this window?')
            dialog.set_title('Close Orchestra')
            detail = ('Stopping Orchestra interrupts active workflows, shuts down its managed services, and disconnects other windows. '
                      'Running workflows: ' + status + '.') if status != 'unavailable' else 'This window cannot stop the original Portal.'
            dialog.format_secondary_text('Disconnect leaves Orchestra and its services running.\n\n' + detail)
            dialog.add_button('_Disconnect', 1)
            dialog.add_button('_Stop Orchestra and close', 2).set_sensitive(status != 'unavailable')
            dialog.add_button('_Cancel', Gtk.ResponseType.CANCEL)
            dialog.set_default_response(1)
            answer = dialog.run()
            dialog.destroy()
            if answer == 1:
                print('disconnect', flush=True)
                window.destroy()
            elif answer == 2 and status != 'unavailable':
                window.set_title('Stopping Orchestra…')
                print('stop', flush=True)
            else:
                state['asking'] = False
                print('cancel', flush=True)
        elif line.startswith('error '):
            window.set_title('Orchestra')
            dialog = Gtk.MessageDialog(transient_for=window, modal=True, message_type=Gtk.MessageType.WARNING,
                                       buttons=Gtk.ButtonsType.OK, text='Could not confirm shutdown')
            dialog.format_secondary_text(line[6:])
            dialog.run()
            dialog.destroy()
            state['asking'] = False
        return False

    def read_controller():
        for line in sys.stdin:
            GLib.idle_add(controller, line.rstrip('\r\n'))
        GLib.idle_add(controller, 'closed')

    view.connect('decide-policy', policy)
    window.add(view)
    window.connect('delete-event', closing)
    window.connect('destroy', Gtk.main_quit)
    window.show_all()
    view.load_uri(url)
    threading.Thread(target=read_controller, daemon=True).start()
    print('ready', flush=True)
    Gtk.main()


if __name__ == '__main__':
    main(*sys.argv[1:])
