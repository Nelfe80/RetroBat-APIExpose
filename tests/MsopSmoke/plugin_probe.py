from lupa.lua54 import LuaRuntime
import zipfile,socket,sys,time
# Run only with a trusted official MSOP 9.4.5 plugin ZIP. MAME APIs are stubs.
lua=LuaRuntime()
z=zipfile.ZipFile(sys.argv[1])
for module in ['database','native_outputs_by_rom','native_outputs_by_driver']:
 if 'stateoutput/'+module+'.lua' in z.namelist():
  lua.globals().package.loaded['stateoutput/'+module]=lua.execute(z.read('stateoutput/'+module+'.lua'))
def dial(uri):
 print(uri)
 if uri != 'socket.127.0.0.1:8004': raise ValueError(uri)
 global sock
 sock=socket.create_connection(('127.0.0.1',8004),2)
def send(data):
 print(repr(data[:100]))
 sock.sendall(data.encode())
 return len(data)
lua.globals().dial=dial
lua.globals().send=send
lua.execute("""
manager={machine={time=0,system={name="le2"},devices={},memory={regions={}},output={},options={entries={output={value=function() return "none" end}}}}}
emu={attotime={from_seconds=function(n) return 1000*n end,from_msec=function(n) return n end},app_version=function() return "0.289" end,register_start=function(cb) start=cb end,register_stop=function(cb) stop=cb end,
register_frame_done=function(cb) tick=cb end,add_machine_pause_notifier=function(cb) pause=cb end,
file=function(mode) return {open=function(self,uri) return dial(uri) end, write=function(self,data) return send(data) end,close=function() end} end}
""")
plugin=lua.execute(z.read('stateoutput/init.lua'))
plugin.startplugin()
lua.globals().start()
lua.execute("for n=1,3 do manager.machine.time=n*1000 tick() end")
lua.globals().pause()
time.sleep(.2)
lua.globals().stop()
