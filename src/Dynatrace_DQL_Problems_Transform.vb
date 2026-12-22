Option Explicit On
Option Strict On
Option Compare Binary

Imports System
Imports System.IO
Imports System.Text
Imports System.Text.RegularExpressions
Imports System.Data
Imports System.Collections
Imports System.Collections.Generic
Imports System.Globalization
Imports System.Net
Imports System.Net.Http
Imports System.Security.Cryptography
Imports Newtonsoft.Json
Imports Newtonsoft.Json.Linq

' ADDITIONAL REFERENCES REQUIRED: System.Net.Http.dll, Newtonsoft.Json.dll, System.Core.dll
'
' Clientele ITSM transformation script - Dynatrace Davis problems via the Grail DQL Query API.
' Each row is one P1/P2 Davis problem as a case record (25 columns) built so the support team
' can identify the issue, drill into it and cite it in later cases:
'   Reference   CaseHeadline, ExternalReference (problem number), ExternalID (problem id), ProblemUrl
'   What        Title, SuggestedPriority, Category, Status, IssueDetail, StartUtc, EndUtc, DurationMin
'   Where       RootCause, AffectedEntities, ImpactedHosts, ImpactedIPs, Platform
'   Evidence    EvidenceEvents, EvidenceQuery
'   Owner       OwnerTeam, OwnerSource, AlertingProfiles
'   Integration ClienteleAction, ChangeHash, TicketNotes
'
' Clientele should use ExternalID (Dynatrace problem event.id) as the unique matching key.
' ChangeHash changes only when the case content changes (status, issue, root cause, hosts, IPs,
' evidence, owner), so Clientele can skip updates when it is unchanged.
'
' Additional arguments (set per batch in Clientele):
'   DynatracePlatformUrl   https://<env-id>.apps.dynatrace.com                 (required)
'   DynatracePlatformToken dt0s16.... platform token, scope storage:events:read,
'                          storage:entities:read, storage:buckets:read          (required - never hard-code)
'   Mode                   OPEN | RESOLVED | ALL                                 (default OPEN)
'   ProblemLookback        DQL duration, how far back to read problem updates    (default 7d)
'   ResolvedWithin         DQL duration, closed problems ended within            (default 15m)
'   OpenCreatedWithin      DQL duration, only open problems started within; blank = all open (default blank)
'   ExcludeMaintenance     True/False - drop problems raised under a maintenance window (default False)
'   ExcludeMuted           True/False - drop problems muted in Dynatrace         (default False)
'   ExcludeFrequent        True/False - drop problems Davis flags as frequent    (default False)
'   OwnerTagKey            entity tag key that names the owning team             (default Support Owner)
'   ProblemUrlTemplate     {PlatformUrl}, {ProblemId}, {DisplayId} placeholders
'   RequestTimeoutMs       how long one execute/poll call may wait for a result   (default 10000)
'   MaxWaitSeconds         total time to wait for each query to finish           (default 120)
'   MaxResultRecords       safety cap; the run fails rather than silently truncating (default 5000)
'   AddJson                True/False - add the raw DQL record as a Json column  (default False)
'
' OwnerTeam is the first value found in this order: OwnerTagKey entity tag, primary_tags.application,
' dt.security_context, dt.cost.costcenter, k8s namespace, host group. OwnerSource says which one.

Public Class TransformationScript

	Private Const QueryExecutePath As String = "/platform/storage/query/v1/query:execute"
	Private Const QueryPollPath As String = "/platform/storage/query/v1/query:poll"
	Private Const EvidenceIdsPerQuery As Integer = 200

	Private Class EvidenceEvent
		Public Name As String
		Public EventType As String
		Public Query As String
	End Class

	Public Sub Transform(ByVal dt As System.Data.DataTable, ByVal additionalArguments As SortedList)

		System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12

		Dim platformUrl As String = Me.GetArgument(additionalArguments, "DynatracePlatformUrl", String.Empty)
		Dim platformToken As String = Me.GetArgument(additionalArguments, "DynatracePlatformToken", String.Empty)
		Dim mode As String = Me.GetArgument(additionalArguments, "Mode", "OPEN").ToUpperInvariant()
		Dim problemLookback As String = Me.GetDurationArgument(additionalArguments, "ProblemLookback", "7d")
		Dim resolvedWithin As String = Me.GetDurationArgument(additionalArguments, "ResolvedWithin", "15m")
		Dim openCreatedWithin As String = Me.GetDurationArgument(additionalArguments, "OpenCreatedWithin", String.Empty)
		Dim excludeMaintenance As Boolean = Me.GetBooleanArgument(additionalArguments, "ExcludeMaintenance", False)
		Dim excludeMuted As Boolean = Me.GetBooleanArgument(additionalArguments, "ExcludeMuted", False)
		Dim excludeFrequent As Boolean = Me.GetBooleanArgument(additionalArguments, "ExcludeFrequent", False)
		Dim ownerTagKey As String = Me.GetArgument(additionalArguments, "OwnerTagKey", "Support Owner")
		Dim problemUrlTemplate As String = Me.GetArgument(additionalArguments, "ProblemUrlTemplate", "{PlatformUrl}/ui/apps/dynatrace.davis.problems/problem/{ProblemId}")
		Dim requestTimeoutMs As Integer = Me.GetIntegerArgument(additionalArguments, "RequestTimeoutMs", 10000)
		Dim maxWaitSeconds As Integer = Me.GetIntegerArgument(additionalArguments, "MaxWaitSeconds", 120)
		Dim maxResultRecords As Integer = Me.GetIntegerArgument(additionalArguments, "MaxResultRecords", 5000)
		Dim addJson As Boolean = Me.GetBooleanArgument(additionalArguments, "AddJson", False)

		If String.IsNullOrWhiteSpace(platformUrl) Then Throw New ApplicationException("DynatracePlatformUrl has not been configured (expected https://<env-id>.apps.dynatrace.com).")
		If String.IsNullOrWhiteSpace(platformToken) Then Throw New ApplicationException("DynatracePlatformToken has not been configured.")
		If mode <> "OPEN" AndAlso mode <> "RESOLVED" AndAlso mode <> "ALL" Then Throw New ApplicationException("Mode must be OPEN, RESOLVED or ALL.")
		platformUrl = platformUrl.Trim().TrimEnd("/"c)

		Me.DefineColumns(dt, addJson)

		Dim query As String = Me.BuildQuery(mode, problemLookback, resolvedWithin, openCreatedWithin, excludeMaintenance, excludeMuted, excludeFrequent)

		Using httpClient As New HttpClient()
			httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(30, (requestTimeoutMs \ 1000) + 30))
			httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + platformToken)
			httpClient.DefaultRequestHeaders.Accept.Add(New System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"))

			Dim result As JObject = Me.RunQuery(httpClient, platformUrl, query, requestTimeoutMs, maxWaitSeconds, maxResultRecords)
			Dim records As JArray = TryCast(result("records"), JArray)
			If records Is Nothing Then records = New JArray()
			If records.Count >= maxResultRecords Then Throw New ApplicationException("DQL result reached MaxResultRecords (" + maxResultRecords.ToString() + "); narrow the query or raise the cap so no problems are silently dropped.")

			' Query 2: evidence events. A failure here must not stop tickets being raised, so the
			' rows are still written and TicketNotes says the evidence could not be read.
			Dim evidence As Dictionary(Of String, EvidenceEvent) = Nothing
			Try
				evidence = Me.FetchEvidence(httpClient, platformUrl, records, problemLookback, requestTimeoutMs, maxWaitSeconds)
			Catch ex As Exception
				evidence = Nothing
			End Try

			For Each record As JToken In records
				Me.AddProblemRow(dt, record, evidence, platformUrl, problemUrlTemplate, ownerTagKey, addJson)
			Next
		End Using

		dt.AcceptChanges()
	End Sub

	' -------------------------------------------------------------------------------------
	' DQL (keep identical in logic to src/Dynatrace_Problems_Host_Enrichment.dql and
	' src/Dynatrace_Problem_Evidence_Events.dql)
	' -------------------------------------------------------------------------------------

	Private Function BuildQuery(ByVal mode As String, ByVal problemLookback As String, ByVal resolvedWithin As String, ByVal openCreatedWithin As String, ByVal excludeMaintenance As Boolean, ByVal excludeMuted As Boolean, ByVal excludeFrequent As Boolean) As String
		Dim openClause As String = "event.status == ""ACTIVE"""
		If Not String.IsNullOrEmpty(openCreatedWithin) Then openClause = "(" + openClause + " and event.start >= now() - " + openCreatedWithin + ")"
		Dim resolvedClause As String = "(event.status == ""CLOSED"" and event.end >= now() - " + resolvedWithin + ")"
		Dim statusClause As String
		Select Case mode
			Case "OPEN" : statusClause = openClause
			Case "RESOLVED" : statusClause = resolvedClause
			Case Else : statusClause = openClause + " or " + resolvedClause
		End Select

		Dim q As New StringBuilder()
		q.AppendLine("fetch dt.davis.problems, from: now() - " + problemLookback)
		q.AppendLine("| dedup event.id, sort: { timestamp desc }")
		q.AppendLine("| filter isFalseOrNull(dt.davis.is_duplicate)")
		q.AppendLine("| filter " + statusClause)
		q.AppendLine("| filter in(event.category, array(""AVAILABILITY"", ""ERROR"", ""SLOWDOWN"", ""RESOURCE_CONTENTION"", ""MONITORING_UNAVAILABLE""))")
		If excludeMaintenance Then q.AppendLine("| filter isFalseOrNull(maintenance.is_under_maintenance)")
		If excludeMuted Then q.AppendLine("| filter isNull(dt.davis.mute.status) or dt.davis.mute.status != ""MUTED""")
		If excludeFrequent Then q.AppendLine("| filter isFalseOrNull(dt.davis.is_frequent_event)")
		q.AppendLine("| fieldsAdd problemHostNames = host.name, davisHosts = arrayRemoveNulls(arrayFlatten(array(dt.entity.host)))")
		q.AppendLine("| fieldsAdd entityIds = arrayRemoveNulls(arrayDistinct(arrayConcat(affected_entity_ids, array(root_cause_entity_id))))")
		q.AppendLine("| fieldsAdd entityIds = if(arraySize(entityIds) > 0, entityIds, else: array(""NO_ENTITY""))")
		q.AppendLine("| expand entityId = entityIds")
		q.AppendLine("| lookup [")
		q.AppendLine("    fetch dt.entity.host, from: now() - " + problemLookback)
		q.AppendLine("    | fields id, entityName = entity.name, hostIds = array(id)")
		q.AppendLine("    | append [ fetch dt.entity.service, from: now() - " + problemLookback + " | fields id, entityName = entity.name, hostIds = arrayFlatten(array(runs_on[dt.entity.host])) ]")
		q.AppendLine("    | append [ fetch dt.entity.process_group_instance, from: now() - " + problemLookback + " | fields id, entityName = entity.name, hostIds = arrayFlatten(array(belongs_to[dt.entity.host])) ]")
		q.AppendLine("    | append [ fetch dt.entity.process_group, from: now() - " + problemLookback + " | fields id, entityName = entity.name, hostIds = arrayFlatten(array(runs_on[dt.entity.host])) ]")
		q.AppendLine("  ], sourceField: entityId, lookupField: id, prefix: ""e.""")
		q.AppendLine("| fieldsAdd hostList = if(arraySize(davisHosts) > 0, davisHosts, else: arrayRemoveNulls(e.hostIds))")
		q.AppendLine("| fieldsAdd hostList = if(arraySize(hostList) > 0, hostList, else: array(""NO_HOST""))")
		q.AppendLine("| expand hostId = hostList")
		q.AppendLine("| lookup [ fetch dt.entity.host, from: now() - " + problemLookback + " | fields id, hostName = entity.name, ipAddress, hostGroupName ], sourceField: hostId, lookupField: id, prefix: ""h.""")
		q.AppendLine("| summarize {")
		q.AppendLine("    displayId = takeFirst(display_id), title = takeFirst(event.name), category = takeFirst(event.category),")
		q.AppendLine("    status = takeFirst(event.status), startTime = takeFirst(event.start), endTime = takeFirst(event.end),")
		q.AppendLine("    durationNs = takeFirst(resolved_problem_duration), description = takeFirst(event.description),")
		q.AppendLine("    rootCauseEntityId = takeFirst(root_cause_entity_id), rootCauseEntityName = takeFirst(root_cause_entity_name),")
		q.AppendLine("    rootCauseDisplayName = takeFirst(root_cause.smartscape_entity[name]),")
		q.AppendLine("    affectedEntityIds = arrayRemoveNulls(takeFirst(affected_entity_ids)),")
		q.AppendLine("    affectedEntityNames = arrayRemoveNulls(takeFirst(affected_entity_names)),")
		q.AppendLine("    problemHostNames = arrayRemoveNulls(takeFirst(problemHostNames)),")
		q.AppendLine("    eventIds = arrayRemoveNulls(takeFirst(dt.davis.event_ids)),")
		q.AppendLine("    alertingProfiles = arrayRemoveNulls(takeFirst(labels.alerting_profile)),")
		q.AppendLine("    entityTags = arrayRemoveNulls(takeFirst(entity_tags)),")
		q.AppendLine("    application = takeFirst(primary_tags.application), securityContext = takeFirst(dt.security_context),")
		q.AppendLine("    costCentre = takeFirst(dt.cost.costcenter),")
		q.AppendLine("    cloudProvider = takeFirst(cloud.provider), cloudRegion = takeFirst(cloud.region),")
		q.AppendLine("    azureLocation = takeFirst(azure.location), azureResourceGroup = takeFirst(azure.resource.group),")
		q.AppendLine("    awsAccountId = takeFirst(aws.account.id), gcpProjectId = takeFirst(gcp.project.id),")
		q.AppendLine("    k8sCluster = takeFirst(k8s.cluster.name), k8sNamespace = takeFirst(k8s.namespace.name), k8sWorkload = takeFirst(k8s.workload.name),")
		q.AppendLine("    impactedHostIds = arrayRemoveNulls(collectDistinct(h.id)),")
		q.AppendLine("    impactedHostNames = arrayRemoveNulls(collectDistinct(h.hostName)),")
		q.AppendLine("    impactedIpAddresses = arrayRemoveNulls(arrayDistinct(arrayFlatten(collectArray(h.ipAddress)))),")
		q.AppendLine("    hostGroups = arrayRemoveNulls(collectDistinct(h.hostGroupName)),")
		q.AppendLine("    rootCauseHostNames = arrayRemoveNulls(collectDistinct(if(entityId == root_cause_entity_id and in(hostId, e.hostIds), h.hostName)))")
		q.AppendLine("  }, by: { problemId = event.id }")
		q.AppendLine("| sort startTime desc")
		Return q.ToString()
	End Function

	' eventIds are validated against a strict pattern before being placed in the DQL string.
	Private Function BuildEvidenceQuery(ByVal eventIds As List(Of String), ByVal problemLookback As String) As String
		Dim quoted As New List(Of String)()
		For Each id As String In eventIds
			quoted.Add("""" + id + """")
		Next
		Dim q As New StringBuilder()
		q.AppendLine("fetch dt.davis.events, from: now() - " + problemLookback)
		q.AppendLine("| filter in(event.id, array(" + String.Join(", ", quoted.ToArray()) + "))")
		q.AppendLine("| dedup event.id, sort: { timestamp desc }")
		q.AppendLine("| fields eventId = event.id, eventName = event.name, eventType = event.type, eventQuery = dt.query")
		Return q.ToString()
	End Function

	Private Function FetchEvidence(ByVal httpClient As HttpClient, ByVal platformUrl As String, ByVal records As JArray, ByVal problemLookback As String, ByVal requestTimeoutMs As Integer, ByVal maxWaitSeconds As Integer) As Dictionary(Of String, EvidenceEvent)
		Dim evidence As New Dictionary(Of String, EvidenceEvent)(StringComparer.Ordinal)
		Dim ids As New List(Of String)()
		Dim seen As New HashSet(Of String)(StringComparer.Ordinal)
		For Each record As JToken In records
			For Each id As String In Me.ToList(record("eventIds"))
				If Regex.IsMatch(id, "^[A-Za-z0-9_.:\-]{1,200}$") AndAlso seen.Add(id) Then ids.Add(id)
			Next
		Next
		For start As Integer = 0 To ids.Count - 1 Step EvidenceIdsPerQuery
			Dim chunk As List(Of String) = ids.GetRange(start, Math.Min(EvidenceIdsPerQuery, ids.Count - start))
			Dim result As JObject = Me.RunQuery(httpClient, platformUrl, Me.BuildEvidenceQuery(chunk, problemLookback), requestTimeoutMs, maxWaitSeconds, EvidenceIdsPerQuery * 2)
			Dim eventRecords As JArray = TryCast(result("records"), JArray)
			If eventRecords Is Nothing Then Continue For
			For Each ev As JToken In eventRecords
				Dim id As String = Me.TokenText(ev("eventId"))
				If String.IsNullOrEmpty(id) OrElse evidence.ContainsKey(id) Then Continue For
				Dim item As New EvidenceEvent()
				item.Name = Me.TokenText(ev("eventName"))
				item.EventType = Me.TokenText(ev("eventType"))
				item.Query = Me.TokenText(ev("eventQuery"))
				evidence.Add(id, item)
			Next
		Next
		Return evidence
	End Function

	' -------------------------------------------------------------------------------------
	' Grail Query API: POST query:execute, then GET query:poll until the query finishes
	' -------------------------------------------------------------------------------------

	Private Function RunQuery(ByVal httpClient As HttpClient, ByVal platformUrl As String, ByVal query As String, ByVal requestTimeoutMs As Integer, ByVal maxWaitSeconds As Integer, ByVal maxResultRecords As Integer) As JObject
		Dim body As New JObject()
		body("query") = query
		body("requestTimeoutMilliseconds") = requestTimeoutMs
		body("maxResultRecords") = maxResultRecords
		body("includeTypes") = False

		Dim started As DateTime = DateTime.UtcNow
		Dim response As JObject
		Using content As New StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json")
			response = Me.SendAndParse(httpClient, httpClient.PostAsync(platformUrl + QueryExecutePath, content).Result, "query:execute")
		End Using

		Do
			Dim state As String = Me.TokenText(response("state")).ToUpperInvariant()
			Select Case state
				Case "SUCCEEDED"
					Dim result As JObject = TryCast(response("result"), JObject)
					If result Is Nothing Then Throw New ApplicationException("Grail query SUCCEEDED but returned no result object.")
					Return result
				Case "RUNNING", "NOT_STARTED"
					Dim requestToken As String = Me.TokenText(response("requestToken"))
					If String.IsNullOrEmpty(requestToken) Then Throw New ApplicationException("Grail query is " + state + " but no requestToken was returned.")
					If (DateTime.UtcNow - started).TotalSeconds > maxWaitSeconds Then Throw New ApplicationException("Grail query did not finish within MaxWaitSeconds (" + maxWaitSeconds.ToString() + ").")
					' The token can contain '+', so it must be URL-encoded exactly once.
					Dim pollUrl As String = platformUrl + QueryPollPath + "?request-token=" + Uri.EscapeDataString(requestToken) + "&request-timeout-milliseconds=" + requestTimeoutMs.ToString(CultureInfo.InvariantCulture)
					response = Me.SendAndParse(httpClient, httpClient.GetAsync(pollUrl).Result, "query:poll")
				Case Else
					Throw New ApplicationException("Grail query ended in state '" + state + "': " + response.ToString(Formatting.None))
			End Select
		Loop
	End Function

	Private Function SendAndParse(ByVal httpClient As HttpClient, ByVal response As HttpResponseMessage, ByVal operation As String) As JObject
		Dim content As String = response.Content.ReadAsStringAsync().Result
		Dim statusCode As Integer = CType(response.StatusCode, Integer)
		If Not response.IsSuccessStatusCode Then Throw New ApplicationException("ERROR calling Dynatrace " + operation + " (HTTP " + statusCode.ToString() + " " + response.ReasonPhrase + "): " + content)
		Return Me.ParseJsonObject(content)
	End Function

	' Grail timestamps carry nanosecond precision; keep them as raw strings rather than letting
	' Json.NET convert them to DateTime.
	Private Function ParseJsonObject(ByVal json As String) As JObject
		Using stringReader As New StringReader(json)
			Using jsonReader As New JsonTextReader(stringReader)
				jsonReader.DateParseHandling = DateParseHandling.None
				Return JObject.Load(jsonReader)
			End Using
		End Using
	End Function

	' -------------------------------------------------------------------------------------
	' Clientele rows
	' -------------------------------------------------------------------------------------

	Private Sub DefineColumns(ByVal dt As DataTable, ByVal addJson As Boolean)
		dt.Columns.Clear()
		dt.Rows.Clear()
		For Each columnName As String In New String() {
			"CaseHeadline", "ExternalReference", "ExternalID", "ProblemUrl",
			"Title", "SuggestedPriority", "Category", "Status", "IssueDetail", "StartUtc", "EndUtc", "DurationMin",
			"RootCause", "AffectedEntities", "ImpactedHosts", "ImpactedIPs", "Platform",
			"EvidenceEvents", "EvidenceQuery",
			"OwnerTeam", "OwnerSource", "AlertingProfiles",
			"ClienteleAction", "ChangeHash", "TicketNotes"}
			dt.Columns.Add(columnName)
		Next
		If addJson Then dt.Columns.Add("Json")
	End Sub

	Private Sub AddProblemRow(ByVal dt As DataTable, ByVal record As JToken, ByVal evidence As Dictionary(Of String, EvidenceEvent), ByVal platformUrl As String, ByVal problemUrlTemplate As String, ByVal ownerTagKey As String, ByVal addJson As Boolean)
		Dim problemId As String = Me.TokenText(record("problemId"))
		If String.IsNullOrEmpty(problemId) Then Return

		Dim category As String = Me.TokenText(record("category"))
		Dim priority As String = Me.MapPriority(category)
		If priority <> "P1" AndAlso priority <> "P2" Then Return

		Dim displayId As String = Me.TokenText(record("displayId"))
		Dim title As String = Me.TokenText(record("title"))
		Dim status As String = Me.TokenText(record("status"))
		Dim startUtc As DateTimeOffset? = Me.ParseGrailTimestamp(record("startTime"))
		Dim endUtc As DateTimeOffset? = Me.ParseGrailTimestamp(record("endTime"))
		Dim problemUrl As String = problemUrlTemplate.Replace("{PlatformUrl}", platformUrl).Replace("{ProblemId}", Uri.EscapeDataString(problemId)).Replace("{DisplayId}", Uri.EscapeDataString(displayId))

		' What happened: the threshold lines Davis writes as "- ..." bullets in event.description
		Dim issueLines As New List(Of String)()
		For Each line As String In Me.TokenText(record("description")).Split(New Char() {Convert.ToChar(10)}, StringSplitOptions.RemoveEmptyEntries)
			Dim trimmed As String = line.Trim()
			If trimmed.StartsWith("- ", StringComparison.Ordinal) AndAlso Not issueLines.Contains(trimmed.Substring(2).Trim()) Then issueLines.Add(trimmed.Substring(2).Trim())
		Next
		Dim issueDetail As String = String.Join("; ", issueLines.ToArray())

		Dim durationMin As String = String.Empty
		If String.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase) Then
			Dim durationNs As Long
			If Long.TryParse(Me.TokenText(record("durationNs")), NumberStyles.Integer, CultureInfo.InvariantCulture, durationNs) Then
				durationMin = Math.Round(durationNs / 60000000000.0).ToString(CultureInfo.InvariantCulture)
			ElseIf startUtc.HasValue AndAlso endUtc.HasValue Then
				durationMin = Math.Round((endUtc.Value - startUtc.Value).TotalMinutes).ToString(CultureInfo.InvariantCulture)
			End If
		End If

		' Where
		Dim rootCauseId As String = Me.TokenText(record("rootCauseEntityId"))
		Dim rootCauseName As String = Me.TokenText(record("rootCauseDisplayName"))
		If String.IsNullOrEmpty(rootCauseName) Then rootCauseName = Me.TokenText(record("rootCauseEntityName"))
		Dim rootCause As String = String.Empty
		If Not String.IsNullOrEmpty(rootCauseId) Then rootCause = If(String.IsNullOrEmpty(rootCauseName), rootCauseId, rootCauseName + " [" + rootCauseId + "]")

		' Ids and names are parallel arrays, so they are read without de-duplication to keep them aligned
		Dim affectedIds As List(Of String) = Me.ToParallelList(record("affectedEntityIds"))
		Dim affectedNames As List(Of String) = Me.ToParallelList(record("affectedEntityNames"))
		Dim affected As New List(Of String)()
		For i As Integer = 0 To affectedIds.Count - 1
			affected.Add(If(i < affectedNames.Count, affectedNames(i) + " [" + affectedIds(i) + "]", affectedIds(i)))
		Next

		' Root-cause hosts first, then the others in name order, so the list (and ChangeHash) is stable
		Dim hosts As List(Of String) = Me.ToList(record("rootCauseHostNames"))
		Dim otherHosts As List(Of String) = Me.ToList(record("impactedHostNames"))
		otherHosts.Sort(StringComparer.OrdinalIgnoreCase)
		For Each h As String In otherHosts
			If Not Me.ContainsIgnoreCase(hosts, h) Then hosts.Add(h)
		Next
		Dim aliases As New List(Of String)()
		For Each a As String In Me.ToList(record("problemHostNames"))
			Dim related As Boolean = False
			For Each h As String In hosts
				If String.Equals(a, h, StringComparison.OrdinalIgnoreCase) OrElse h.StartsWith(a + ".", StringComparison.OrdinalIgnoreCase) OrElse a.StartsWith(h + ".", StringComparison.OrdinalIgnoreCase) Then related = True
			Next
			If Not related AndAlso Not Me.ContainsIgnoreCase(aliases, a) Then aliases.Add(a)
		Next
		Dim impactedHosts As String
		If hosts.Count = 0 Then
			impactedHosts = String.Join("; ", aliases.ToArray())
		ElseIf aliases.Count = 0 Then
			impactedHosts = String.Join("; ", hosts.ToArray())
		ElseIf hosts.Count = 1 Then
			impactedHosts = hosts(0) + " (also: " + String.Join(", ", aliases.ToArray()) + ")"
		Else
			impactedHosts = String.Join("; ", hosts.ToArray()) + "; also: " + String.Join(", ", aliases.ToArray())
		End If

		Dim ips As List(Of String) = Me.ToList(record("impactedIpAddresses"))
		ips.Sort(StringComparer.Ordinal)
		Dim impactedIps As String = String.Join("; ", ips.ToArray())

		Dim platform As String = String.Empty
		Dim provider As String = Me.JoinArray(record("cloudProvider"), ", ")
		If provider.Length > 0 Then
			Dim parts As New List(Of String)()
			parts.Add(provider.Substring(0, 1).ToUpperInvariant() + provider.Substring(1).ToLowerInvariant())
			Dim region As String = Me.FirstNonEmpty(Me.JoinArray(record("cloudRegion"), ", "), Me.JoinArray(record("azureLocation"), ", "))
			Dim account As String = Me.FirstNonEmpty(Me.JoinArray(record("azureResourceGroup"), ", "), Me.FirstNonEmpty(Me.JoinArray(record("awsAccountId"), ", "), Me.JoinArray(record("gcpProjectId"), ", ")))
			If region.Length > 0 Then parts.Add(region)
			If account.Length > 0 Then parts.Add(account)
			platform = String.Join(" · ", parts.ToArray())
		Else
			Dim k8s As New List(Of String)()
			For Each fieldName As String In New String() {"k8sCluster", "k8sNamespace", "k8sWorkload"}
				Dim v As String = Me.JoinArray(record(fieldName), ", ")
				If v.Length > 0 Then k8s.Add(v)
			Next
			If Me.JoinArray(record("k8sCluster"), ", ").Length > 0 Then platform = "Kubernetes · " + String.Join(" / ", k8s.ToArray())
		End If

		' Evidence: event order follows dt.davis.event_ids; the main signal is the first event that is not a metric changepoint
		Dim evidenceEvents As String = String.Empty
		Dim evidenceQuery As String = String.Empty
		If evidence IsNot Nothing Then
			Dim names As New List(Of String)()
			Dim primaryQuery As String = Nothing
			Dim anyPrimary As Boolean = False
			Dim allEvents As New List(Of EvidenceEvent)()
			For Each id As String In Me.ToList(record("eventIds"))
				If evidence.ContainsKey(id) Then allEvents.Add(evidence(id))
			Next
			Dim counts As New Dictionary(Of String, Integer)(StringComparer.Ordinal)
			For Each ev As EvidenceEvent In allEvents
				Dim label As String = ev.Name + If(String.IsNullOrEmpty(ev.EventType), String.Empty, " (" + ev.EventType + ")")
				If counts.ContainsKey(label) Then
					counts(label) += 1
				Else
					counts.Add(label, 1)
					names.Add(label)
				End If
				If Not Me.IsChangepoint(ev) Then anyPrimary = True
			Next
			For i As Integer = 0 To names.Count - 1
				If counts(names(i)) > 1 Then names(i) = names(i) + " x" + counts(names(i)).ToString(CultureInfo.InvariantCulture)
			Next
			For Each ev As EvidenceEvent In allEvents
				If (Not anyPrimary OrElse Not Me.IsChangepoint(ev)) AndAlso primaryQuery Is Nothing AndAlso Not String.IsNullOrEmpty(ev.Query) Then primaryQuery = ev.Query
			Next
			evidenceEvents = String.Join("; ", names.ToArray())
			If primaryQuery IsNot Nothing Then evidenceQuery = primaryQuery
		End If

		' Owner
		Dim ownerTeam As String = String.Empty
		Dim ownerSource As String = String.Empty
		For Each tag As String In Me.ToList(record("entityTags"))
			Dim t As String = Regex.Replace(tag, "^\[[^\]]*\]", String.Empty)
			Dim colon As Integer = t.IndexOf(":"c)
			If colon > 0 AndAlso String.Equals(t.Substring(0, colon).Trim(), ownerTagKey, StringComparison.OrdinalIgnoreCase) AndAlso t.Substring(colon + 1).Trim().Length > 0 Then
				ownerTeam = t.Substring(colon + 1).Trim()
				ownerSource = ownerTagKey + " tag"
				Exit For
			End If
		Next
		Dim chain As String(,) = {{"application", "primary_tags.application"}, {"securityContext", "dt.security_context"}, {"costCentre", "cost centre"}, {"k8sNamespace", "k8s namespace"}, {"hostGroups", "host group"}}
		For i As Integer = 0 To chain.GetLength(0) - 1
			If ownerTeam.Length > 0 Then Exit For
			Dim values As List(Of String) = Me.ToList(record(chain(i, 0)))
			If values.Count > 0 Then
				ownerTeam = values(0)
				ownerSource = chain(i, 1)
			End If
		Next
		If ownerTeam.Length = 0 Then
			ownerTeam = "UNROUTED"
			ownerSource = "none"
		End If
		Dim alertingProfiles As String = Me.JoinArray(record("alertingProfiles"), "; ")

		' Reference: one line to cite the case, e.g. "[P2] P-2612396 CPU Saturation: jenkins.war on Ryanxavier (172.16.0.4), 2026-12-14"
		Dim subject As String = rootCauseName
		If String.IsNullOrEmpty(subject) AndAlso affectedNames.Count > 0 Then subject = affectedNames(0)
		Dim headline As New StringBuilder("[" + priority + "] " + displayId + " " + title)
		If Not String.IsNullOrEmpty(subject) Then headline.Append(": " + subject)
		If hosts.Count > 0 Then
			Dim shortHost As String = hosts(0).Split("."c)(0)
			If String.IsNullOrEmpty(subject) OrElse subject.IndexOf(shortHost, StringComparison.OrdinalIgnoreCase) < 0 Then headline.Append(If(String.IsNullOrEmpty(subject), ": ", " on ") + shortHost)
		End If
		Dim headlineIp As String = Me.PickHeadlineIp(ips)
		If headlineIp.Length > 0 Then headline.Append(" (" + headlineIp + ")")
		If startUtc.HasValue Then headline.Append(", " + startUtc.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
		Dim caseHeadline As String = headline.ToString()

		' Integration
		Dim action As String = If(String.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase), "RESOLVE", "CREATE_OR_UPDATE")
		Dim changeHash As String = Me.ShortHash(String.Join(Convert.ToChar(10).ToString(), New String() {status, issueDetail, rootCause, impactedHosts, impactedIps, evidenceEvents, ownerTeam}))

		Dim startText As String = If(startUtc.HasValue, startUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), String.Empty)
		Dim endText As String = If(endUtc.HasValue, endUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), String.Empty)

		Dim notes As New StringBuilder()
		notes.AppendLine(caseHeadline)
		notes.AppendLine()
		notes.AppendLine("WHAT    " + title + " (" + category + ", " + priority + ", " + status + ")")
		notes.AppendLine("        " + Me.Dash(issueDetail))
		notes.AppendLine("WHERE   root cause " + Me.Dash(rootCause))
		notes.AppendLine("        hosts " + Me.Dash(impactedHosts))
		notes.AppendLine("        IPs " + Me.Dash(impactedIps))
		If platform.Length > 0 Then notes.AppendLine("        platform " + platform)
		notes.AppendLine("WHEN    " + If(startUtc.HasValue, startUtc.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), "-") + " to " + If(endUtc.HasValue, endUtc.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), "ongoing") + " UTC" + If(durationMin.Length > 0, " (" + durationMin + " min)", String.Empty))
		notes.AppendLine("OWNER   " + ownerTeam + " (via " + ownerSource + ")")
		notes.AppendLine("WHY     " + If(evidence Is Nothing, "evidence lookup failed this run, see Dynatrace", Me.Dash(evidenceEvents)))
		notes.AppendLine("REF     " + displayId + " / " + problemId)
		notes.AppendLine("        " + problemUrl)

		Dim newRow As DataRow = dt.NewRow()
		newRow("CaseHeadline") = caseHeadline
		newRow("ExternalReference") = displayId
		newRow("ExternalID") = problemId
		newRow("ProblemUrl") = problemUrl
		newRow("Title") = title
		newRow("SuggestedPriority") = priority
		newRow("Category") = category
		newRow("Status") = status
		newRow("IssueDetail") = issueDetail
		newRow("StartUtc") = startText
		newRow("EndUtc") = endText
		newRow("DurationMin") = durationMin
		newRow("RootCause") = rootCause
		newRow("AffectedEntities") = String.Join("; ", affected.ToArray())
		newRow("ImpactedHosts") = impactedHosts
		newRow("ImpactedIPs") = impactedIps
		newRow("Platform") = platform
		newRow("EvidenceEvents") = evidenceEvents
		newRow("EvidenceQuery") = evidenceQuery
		newRow("OwnerTeam") = ownerTeam
		newRow("OwnerSource") = ownerSource
		newRow("AlertingProfiles") = alertingProfiles
		newRow("ClienteleAction") = action
		newRow("ChangeHash") = changeHash
		newRow("TicketNotes") = notes.ToString().Trim()
		If addJson Then newRow("Json") = record.ToString(Formatting.None)
		dt.Rows.Add(newRow)
	End Sub

	' Grail event.category values. SLOWDOWN is the Grail name for Problems API v2 PERFORMANCE.
	Private Function MapPriority(ByVal category As String) As String
		Select Case category.ToUpperInvariant()
			Case "AVAILABILITY"
				Return "P1"
			Case "ERROR", "SLOWDOWN", "PERFORMANCE", "RESOURCE_CONTENTION", "RESOURCE", "MONITORING_UNAVAILABLE"
				Return "P2"
			Case "CUSTOM_ALERT"
				Return "P3"
			Case "INFO"
				Return "P4"
			Case Else
				Return "P3"
		End Select
	End Function

	Private Function IsChangepoint(ByVal ev As EvidenceEvent) As Boolean
		Return String.Equals(ev.EventType, "METRIC_CHANGEPOINT", StringComparison.OrdinalIgnoreCase) OrElse ev.Name.StartsWith("Metric changepoint", StringComparison.OrdinalIgnoreCase)
	End Function

	' First private IPv4 (10.x, then 192.168.x), else any IPv4 that is not link-local, else the first address.
	Private Function PickHeadlineIp(ByVal ips As List(Of String)) As String
		Dim v4 As New List(Of String)()
		For Each ip As String In ips
			If Regex.IsMatch(ip, "^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$") AndAlso Not ip.StartsWith("169.254.", StringComparison.Ordinal) Then v4.Add(ip)
		Next
		For Each prefix As String In New String() {"10.", "192.168."}
			For Each ip As String In v4
				If ip.StartsWith(prefix, StringComparison.Ordinal) Then Return ip
			Next
		Next
		If v4.Count > 0 Then Return v4(0)
		If ips.Count > 0 Then Return ips(0)
		Return String.Empty
	End Function

	Private Function ShortHash(ByVal text As String) As String
		Using sha As SHA1 = SHA1.Create()
			Dim bytes As Byte() = sha.ComputeHash(Encoding.UTF8.GetBytes(text))
			Dim sb As New StringBuilder()
			For i As Integer = 0 To 5
				sb.Append(bytes(i).ToString("x2", CultureInfo.InvariantCulture))
			Next
			Return sb.ToString()
		End Using
	End Function

	' -------------------------------------------------------------------------------------
	' Helpers
	' -------------------------------------------------------------------------------------

	' Accepts "2026-11-27T10:15:30.123456789Z" (trims fractions beyond 7 digits) or epoch numbers.
	Private Function ParseGrailTimestamp(ByVal token As JToken) As DateTimeOffset?
		Dim text As String = Me.TokenText(token)
		If String.IsNullOrEmpty(text) Then Return Nothing
		Dim epoch As Long
		If Long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, epoch) Then
			If epoch > 100000000000000000L Then Return DateTimeOffset.FromUnixTimeMilliseconds(epoch \ 1000000L) ' nanoseconds
			Return DateTimeOffset.FromUnixTimeMilliseconds(epoch)
		End If
		text = Regex.Replace(text, "(\.\d{7})\d+", "$1")
		Dim parsed As DateTimeOffset
		If DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal Or DateTimeStyles.AdjustToUniversal, parsed) Then Return parsed.ToUniversalTime()
		Return Nothing
	End Function

	' Flattens a string, array or nested array into distinct non-empty values, keeping their order.
	Private Function ToList(ByVal token As JToken) As List(Of String)
		Dim values As New List(Of String)()
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return values
		If token.Type <> JTokenType.Array Then
			Dim one As String = Me.TokenText(token)
			If Not String.IsNullOrWhiteSpace(one) AndAlso one <> "NO_HOST" AndAlso one <> "NO_ENTITY" Then values.Add(one)
			Return values
		End If
		For Each item As JToken In CType(token, JArray)
			For Each value As String In Me.ToList(item)
				If Not Me.ContainsIgnoreCase(values, value) Then values.Add(value)
			Next
		Next
		Return values
	End Function

	Private Function ToParallelList(ByVal token As JToken) As List(Of String)
		Dim values As New List(Of String)()
		Dim items As JArray = TryCast(token, JArray)
		If items Is Nothing Then Return Me.ToList(token)
		For Each item As JToken In items
			values.Add(Me.TokenText(item))
		Next
		Return values
	End Function

	Private Function JoinArray(ByVal token As JToken, ByVal separator As String) As String
		Return String.Join(separator, Me.ToList(token).ToArray())
	End Function

	Private Function ContainsIgnoreCase(ByVal values As List(Of String), ByVal value As String) As Boolean
		For Each v As String In values
			If String.Equals(v, value, StringComparison.OrdinalIgnoreCase) Then Return True
		Next
		Return False
	End Function

	Private Function FirstNonEmpty(ByVal a As String, ByVal b As String) As String
		Return If(String.IsNullOrEmpty(a), b, a)
	End Function

	Private Function Dash(ByVal value As String) As String
		Return If(String.IsNullOrEmpty(value), "-", value)
	End Function

	Private Function TokenText(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Return token.ToString()
	End Function

	Private Function GetArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As String) As String
		If additionalArguments IsNot Nothing AndAlso additionalArguments.ContainsKey(argumentName) AndAlso additionalArguments(argumentName) IsNot Nothing Then
			Dim value As String = Convert.ToString(additionalArguments(argumentName), CultureInfo.InvariantCulture).Trim()
			If value.Length > 0 Then Return value
		End If
		Return defaultValue
	End Function

	' Only plain DQL durations (e.g. 15m, 2h, 7d) are accepted so arguments cannot inject DQL.
	Private Function GetDurationArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As String) As String
		Dim value As String = Me.GetArgument(additionalArguments, argumentName, defaultValue)
		If String.IsNullOrEmpty(value) Then Return String.Empty
		If Not Regex.IsMatch(value, "^\d{1,5}(s|m|h|d)$") Then Throw New ApplicationException(argumentName + " must be a DQL duration such as 15m, 2h or 7d (got '" + value + "').")
		Return value
	End Function

	Private Function GetIntegerArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As Integer) As Integer
		Dim parsedValue As Integer
		If Integer.TryParse(Me.GetArgument(additionalArguments, argumentName, defaultValue.ToString(CultureInfo.InvariantCulture)), NumberStyles.Integer, CultureInfo.InvariantCulture, parsedValue) AndAlso parsedValue > 0 Then Return parsedValue
		Return defaultValue
	End Function

	Private Function GetBooleanArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As Boolean) As Boolean
		Dim value As String = Me.GetArgument(additionalArguments, argumentName, defaultValue.ToString())
		Dim parsedValue As Boolean = defaultValue
		If Boolean.TryParse(value, parsedValue) Then Return parsedValue
		If value = "1" Then Return True
		If value = "0" Then Return False
		Return defaultValue
	End Function

End Class
