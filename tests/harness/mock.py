# Offline mock of the Grail Query API: execute always answers 202 RUNNING with a requestToken containing "+",
# poll answers SUCCEEDED with fixed sample records. Wrong bearer token -> 401. Listens on 127.0.0.1:8765.
import json, sys
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import urlparse, parse_qs
TOKEN = "abc+def/xyz=="
log = []
RECORDS = [
 {"problemId":"-4364447834393451839_1764230400000V2","displayId":"P-251127","title":"Host unavailable","category":"AVAILABILITY",
  "status":"ACTIVE","startTime":"2026-11-27T10:15:30.123456789Z","endTime":None,"impactLevel":["Infrastructure"],"affectedUsers":None,
  "rootCauseEntityId":"HOST-A9449CACDE12B2BF","rootCauseEntityName":"srv-db01","underMaintenance":False,"frequentEvent":False,
  "affectedEntityIds":["HOST-A9449CACDE12B2BF","SERVICE-1"],"affectedEntityNames":["srv-db01","OrderService"],
  "impactedHostIds":["HOST-A9449CACDE12B2BF","HOST-B"],"impactedHostNames":["srv-db01","srv-app02"],
  "impactedIpAddresses":["10.1.2.3","10.1.2.4"],"impactedDnsNames":["srv-db01.corp.local"],
  "hostGroups":["PROD_DB"],"hostTags":["SupportTeam:DBA","Environment:Prod"],"rootCauseHostNames":["srv-db01"]},
 {"problemId":"x2","displayId":"P-251128","title":"Custom alert","category":"CUSTOM_ALERT","status":"ACTIVE",
  "startTime":"2026-11-27T10:16:00.000000000Z","impactedHostNames":[]},
 {"problemId":"x3","displayId":"P-251129","title":"Response time degradation","category":"SLOWDOWN","status":"CLOSED",
  "startTime":"2026-11-27T09:00:00.5Z","endTime":"2026-11-27T10:05:00.000000001Z","affectedEntityIds":["SERVICE-9"],
  "impactedHostNames":[],"impactedIpAddresses":[["10.9.9.9"]]},
]
class H(BaseHTTPRequestHandler):
    def log_message(self,*a): pass
    def _send(self, code, obj):
        b=json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type","application/json")
        self.send_header("Content-Length",str(len(b))); self.end_headers(); self.wfile.write(b)
    def do_POST(self):
        n=int(self.headers.get("Content-Length",0)); body=json.loads(self.rfile.read(n))
        open("last_query.dql","w").write(body["query"]); open("last_body.json","w").write(json.dumps({k:v for k,v in body.items() if k!="query"}))
        if self.headers.get("Authorization")!="Bearer dt0s16.TEST":
            self._send(401, {"error":{"code":401,"message":"Authentication required"}}); return
        assert self.path=="/platform/storage/query/v1/query:execute", self.path
        self._send(202, {"state":"RUNNING","progress":10,"requestToken":TOKEN,"ttlSeconds":60})
    def do_GET(self):
        u=urlparse(self.path); q=parse_qs(u.query)
        assert u.path=="/platform/storage/query/v1/query:poll", u.path
        if q["request-token"][0]!=TOKEN:
            self._send(400, {"error":"bad token "+q["request-token"][0]}); return
        self._send(200, {"state":"SUCCEEDED","progress":100,"result":{"records":RECORDS,"metadata":{}}})
HTTPServer(("127.0.0.1",8765),H).serve_forever()
