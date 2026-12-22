# Offline mock of the Grail Query API: execute always answers 202 RUNNING with a requestToken containing "+",
# poll answers SUCCEEDED with fixed sample records. Wrong bearer token -> 401. Listens on 127.0.0.1:8765.
import json, sys
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import urlparse, parse_qs
TOKEN = "abc+def/xyz=="
log = []
RECORDS = [
 {"problemId":"-4364447834393451839_1764230400000V2","displayId":"P-251127","title":"Host unavailable","category":"AVAILABILITY",
  "status":"ACTIVE","startTime":"2026-11-27T10:15:30.123456789Z","endTime":None,"durationNs":None,
  "description":"# Host unavailable\n\nAvailability: Host or monitoring unavailable\n\n- Host or monitoring unavailable due to connectivity issues\n- Host or monitoring unavailable due to connectivity issues",
  "rootCauseEntityId":"HOST-A9449CACDE12B2BF","rootCauseEntityName":"srv-db01","rootCauseDisplayName":"srv-db01.corp.local",
  "affectedEntityIds":["HOST-A9449CACDE12B2BF","SERVICE-1","SERVICE-2"],"affectedEntityNames":["srv-db01","OrderService","OrderService"],
  "problemHostNames":["srv-db01.corp.local","DBALIAS01"],"eventIds":["ev-1","ev-2","bad\"id) or true"],
  "alertingProfiles":["Default","DBA pager"],"entityTags":["[Environment]Rach Support Owner2:Wrong Team","Support Owner:DBA Team","Environment:Prod"],
  "costCentre":["CC1"],"cloudProvider":None,"k8sCluster":None,
  "impactedHostIds":["HOST-A9449CACDE12B2BF","HOST-B"],"impactedHostNames":["srv-app02","srv-db01"],
  "impactedIpAddresses":["10.1.2.4","fe80::1","10.1.2.3"],"hostGroups":["PROD_DB"],"rootCauseHostNames":["srv-db01"]},
 {"problemId":"x2","displayId":"P-251128","title":"Custom alert","category":"CUSTOM_ALERT","status":"ACTIVE",
  "startTime":"2026-11-27T10:16:00.000000000Z","impactedHostNames":[]},
 {"problemId":"x3","displayId":"P-251129","title":"Response time degradation","category":"SLOWDOWN","status":"CLOSED",
  "startTime":"2026-11-27T09:00:00.5Z","endTime":"2026-11-27T10:05:00.000000001Z","durationNs":"3899500000001",
  "affectedEntityIds":["SERVICE-9"],"affectedEntityNames":["checkout"],"eventIds":["ev-3","ev-4"],
  "cloudProvider":["AZURE"],"azureLocation":["southeastasia"],"azureResourceGroup":["rg-shop"],
  "securityContext":["ShopTeam"],"impactedHostNames":[],"impactedIpAddresses":[["10.9.9.9"]]},
]
EVENTS = [
 {"eventId":"ev-1","eventName":"Host or monitoring unavailable","eventType":"OSI_UNEXPECTEDLY_UNAVAILABLE","eventQuery":None},
 {"eventId":"ev-2","eventName":"Metric changepoint found","eventType":"METRIC_CHANGEPOINT","eventQuery":"timeseries x=avg(dt.host.cpu.usage)"},
 {"eventId":"ev-3","eventName":"Metric changepoint found","eventType":"METRIC_CHANGEPOINT","eventQuery":"timeseries cp=avg(dt.service.request.response_time)"},
 {"eventId":"ev-4","eventName":"Response time degradation","eventType":"SERVICE_SLOWDOWN","eventQuery":"timeseries rt=avg(dt.service.request.response_time)"},
]
import os
FAIL_EVIDENCE = os.environ.get("MOCK_FAIL_EVIDENCE") == "1"
kind = {"last":"problems"}
class H(BaseHTTPRequestHandler):
    def log_message(self,*a): pass
    def _send(self, code, obj):
        b=json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type","application/json")
        self.send_header("Content-Length",str(len(b))); self.end_headers(); self.wfile.write(b)
    def do_POST(self):
        n=int(self.headers.get("Content-Length",0)); body=json.loads(self.rfile.read(n))
        kind["last"] = "events" if body["query"].startswith("fetch dt.davis.events") else "problems"
        if kind["last"] == "events":
            open("last_evidence_query.dql","w").write(body["query"])
            if FAIL_EVIDENCE: self._send(500, {"error":"simulated evidence failure"}); return
        else:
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
        self._send(200, {"state":"SUCCEEDED","progress":100,"result":{"records":EVENTS if kind["last"]=="events" else RECORDS,"metadata":{}}})
HTTPServer(("127.0.0.1",8765),H).serve_forever()
