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
Imports Newtonsoft.Json
Imports Newtonsoft.Json.Linq

' ADDITIONAL REFERENCES REQUIRED: System.Net.Http.dll, Newtonsoft.Json.dll, System.Core.dll
'
' Clientele ITSM transformation script - Dynatrace Davis problems via the Grail DQL Query API.
' Each row is one P1/P2 Davis problem, enriched with the impacted host names, IP addresses,
' DNS names, host groups and host tags so Clientele can correlate servers and route tickets.
'
' Clientele should use ExternalID (Dynatrace problem event.id) as the unique matching key.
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
'   ProblemUrlTemplate     {PlatformUrl}, {ProblemId}, {DisplayId} placeholders
'   RequestTimeoutMs       how long one execute/poll call may wait for a result   (default 10000)
'   MaxWaitSeconds         total time to wait for the query to finish            (default 120)
'   MaxResultRecords       safety cap; the run fails rather than silently truncating (default 5000)
'   AddJson                True/False - add the raw DQL record as a Json column  (default False)

Public Class TransformationScript

	Private Const QueryExecutePath As String = "/platform/storage/query/v1/query:execute"
	Private Const QueryPollPath As String = "/platform/storage/query/v1/query:poll"

	Public Sub Transform(ByVal dt As System.Data.DataTable, ByVal additionalArguments As SortedList)

		System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12

		Dim platformUrl As String = Me.GetArgument(additionalArguments, "DynatracePlatformUrl", String.Empty)
		Dim platformToken As String = Me.GetArgument(additionalArguments, "DynatracePlatformToken", String.Empty)
		Dim mode As String = Me.GetArgument(additionalArguments, "Mode", "OPEN").ToUpperInvariant()
		Dim problemLookback As String = Me.GetDurationArgument(additionalArguments, "ProblemLookback", "7d")
		Dim resolvedWithin As String = Me.GetDurationArgument(additionalArguments, "ResolvedWithin", "15m")
		Dim openCreatedWithin As String = Me.GetDurationArgument(additionalArguments, "OpenCreatedWithin", String.Empty)
		Dim excludeMaintenance As Boolean = Me.GetBooleanArgument(additionalArguments, "ExcludeMaintenance", False)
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

		Dim query As String = Me.BuildQuery(mode, problemLookback, resolvedWithin, openCreatedWithin, excludeMaintenance)

		Using httpClient As New HttpClient()
			httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(30, (requestTimeoutMs \ 1000) + 30))
			httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + platformToken)
			httpClient.DefaultRequestHeaders.Accept.Add(New System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"))

			Dim result As JObject = Me.RunQuery(httpClient, platformUrl, query, requestTimeoutMs, maxWaitSeconds, maxResultRecords)
			Dim records As JArray = TryCast(result("records"), JArray)
			If records Is Nothing Then records = New JArray()
			If records.Count >= maxResultRecords Then Throw New ApplicationException("DQL result reached MaxResultRecords (" + maxResultRecords.ToString() + "); narrow the query or raise the cap so no problems are silently dropped.")

			For Each record As JToken In records
				Me.AddProblemRow(dt, record, platformUrl, problemUrlTemplate, addJson)
			Next
		End Using

		dt.AcceptChanges()
	End Sub

	' -------------------------------------------------------------------------------------
	' DQL
	' -------------------------------------------------------------------------------------

	Private Function BuildQuery(ByVal mode As String, ByVal problemLookback As String, ByVal resolvedWithin As String, ByVal openCreatedWithin As String, ByVal excludeMaintenance As Boolean) As String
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
		q.AppendLine("| fieldsAdd hostList = arrayRemoveNulls(e.hostIds)")
		q.AppendLine("| fieldsAdd hostList = if(arraySize(hostList) > 0, hostList, else: array(""NO_HOST""))")
		q.AppendLine("| expand hostId = hostList")
		q.AppendLine("| lookup [ fetch dt.entity.host, from: now() - " + problemLookback + " | fields id, hostName = entity.name, ipAddress, dnsNames, hostGroupName, osType, tags ], sourceField: hostId, lookupField: id, prefix: ""host.""")
		q.AppendLine("| summarize {")
		q.AppendLine("    affectedEntityIds = arrayRemoveNulls(takeFirst(affected_entity_ids)),")
		q.AppendLine("    affectedEntityNames = arrayRemoveNulls(takeFirst(affected_entity_names)),")
		q.AppendLine("    impactedHostIds = arrayRemoveNulls(collectDistinct(host.id)),")
		q.AppendLine("    impactedHostNames = arrayRemoveNulls(collectDistinct(host.hostName)),")
		q.AppendLine("    impactedIpAddresses = arrayRemoveNulls(arrayDistinct(arrayFlatten(collectArray(host.ipAddress)))),")
		q.AppendLine("    impactedDnsNames = arrayRemoveNulls(arrayDistinct(arrayFlatten(collectArray(host.dnsNames)))),")
		q.AppendLine("    hostGroups = arrayRemoveNulls(collectDistinct(host.hostGroupName)),")
		q.AppendLine("    hostTags = arrayRemoveNulls(arrayDistinct(arrayFlatten(collectArray(host.tags)))),")
		q.AppendLine("    rootCauseHostNames = arrayRemoveNulls(collectDistinct(if(entityId == root_cause_entity_id, host.hostName)))")
		q.AppendLine("  }, by: {")
		q.AppendLine("    problemId = event.id, displayId = display_id, title = event.name, category = event.category,")
		q.AppendLine("    status = event.status, startTime = event.start, endTime = event.end,")
		q.AppendLine("    impactLevel = dt.davis.impact_level, affectedUsers = dt.davis.affected_users_count,")
		q.AppendLine("    rootCauseEntityId = root_cause_entity_id, rootCauseEntityName = root_cause_entity_name,")
		q.AppendLine("    underMaintenance = maintenance.is_under_maintenance, frequentEvent = dt.davis.is_frequent_event")
		q.AppendLine("  }")
		q.AppendLine("| sort startTime desc")
		Return q.ToString()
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
			"SourceSystem", "ExternalID", "ExternalReference", "Summary", "Severity", "SuggestedPriority",
			"DynatraceStatus", "ClienteleAction", "Impact", "AffectedUsers",
			"StartTimeUtc", "EndTimeUtc", "StartTimeUnixMs", "EndTimeUnixMs",
			"AffectedEntityIds", "AffectedEntities", "RootCauseEntity", "RootCauseHostNames",
			"ImpactedHostIds", "ImpactedHostNames", "ImpactedIPAddresses", "ImpactedDnsNames",
			"HostGroups", "HostTags", "UnderMaintenance", "FrequentEvent",
			"ProblemUrl", "TicketNotes"}
			dt.Columns.Add(columnName)
		Next
		If addJson Then dt.Columns.Add("Json")
	End Sub

	Private Sub AddProblemRow(ByVal dt As DataTable, ByVal record As JToken, ByVal platformUrl As String, ByVal problemUrlTemplate As String, ByVal addJson As Boolean)
		Dim problemId As String = Me.TokenText(record("problemId"))
		If String.IsNullOrEmpty(problemId) Then Return

		Dim category As String = Me.TokenText(record("category"))
		Dim suggestedPriority As String = Me.MapPriority(category)
		If suggestedPriority <> "P1" AndAlso suggestedPriority <> "P2" Then Return

		Dim displayId As String = Me.TokenText(record("displayId"))
		Dim title As String = Me.TokenText(record("title"))
		Dim status As String = Me.TokenText(record("status"))
		Dim impact As String = Me.JoinArray(record("impactLevel"), ", ")   ' Grail: array of strings, e.g. ["Infrastructure"]
		Dim startUtc As DateTimeOffset? = Me.ParseGrailTimestamp(record("startTime"))
		Dim endUtc As DateTimeOffset? = Me.ParseGrailTimestamp(record("endTime"))

		Dim affectedEntityIds As String = Me.JoinArray(record("affectedEntityIds"), "; ")
		Dim affectedEntities As String = Me.JoinArray(record("affectedEntityNames"), "; ")
		Dim rootCause As String = Me.TokenText(record("rootCauseEntityName"))
		Dim rootCauseId As String = Me.TokenText(record("rootCauseEntityId"))
		If Not String.IsNullOrEmpty(rootCauseId) Then rootCause = If(String.IsNullOrEmpty(rootCause), rootCauseId, rootCause + " [" + rootCauseId + "]")
		Dim rootCauseHosts As String = Me.JoinArray(record("rootCauseHostNames"), "; ")
		Dim hostIds As String = Me.JoinArray(record("impactedHostIds"), "; ")
		Dim hostNames As String = Me.JoinArray(record("impactedHostNames"), "; ")
		Dim ipAddresses As String = Me.JoinArray(record("impactedIpAddresses"), "; ")
		Dim dnsNames As String = Me.JoinArray(record("impactedDnsNames"), "; ")
		Dim hostGroups As String = Me.JoinArray(record("hostGroups"), "; ")
		Dim hostTags As String = Me.JoinArray(record("hostTags"), "; ")

		Dim action As String = If(String.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase), "RESOLVE", "CREATE_OR_UPDATE")
		Dim problemUrl As String = problemUrlTemplate.Replace("{PlatformUrl}", platformUrl).Replace("{ProblemId}", Uri.EscapeDataString(problemId)).Replace("{DisplayId}", Uri.EscapeDataString(displayId))

		Dim notes As New StringBuilder()
		notes.AppendLine("Dynatrace problem: " + displayId + " - " + title)
		notes.AppendLine("Status: " + status + "   Category: " + category + "   Priority: " + suggestedPriority)
		If Not String.IsNullOrEmpty(impact) Then notes.AppendLine("Impact: " + impact)
		If startUtc.HasValue Then notes.AppendLine("Started (UTC): " + startUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
		If endUtc.HasValue Then notes.AppendLine("Ended (UTC): " + endUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
		If Not String.IsNullOrEmpty(hostNames) Then notes.AppendLine("Impacted hosts: " + hostNames)
		If Not String.IsNullOrEmpty(ipAddresses) Then notes.AppendLine("Impacted IPs: " + ipAddresses)
		If Not String.IsNullOrEmpty(hostGroups) Then notes.AppendLine("Host groups: " + hostGroups)
		If Not String.IsNullOrEmpty(rootCause) Then notes.AppendLine("Root cause: " + rootCause + If(String.IsNullOrEmpty(rootCauseHosts), String.Empty, " on " + rootCauseHosts))
		If Not String.IsNullOrEmpty(affectedEntities) Then notes.AppendLine("Affected entities: " + affectedEntities)
		notes.AppendLine("Dynatrace URL: " + problemUrl)

		Dim newRow As DataRow = dt.NewRow()
		newRow("SourceSystem") = "Dynatrace"
		newRow("ExternalID") = problemId
		newRow("ExternalReference") = displayId
		newRow("Summary") = title
		newRow("Severity") = category
		newRow("SuggestedPriority") = suggestedPriority
		newRow("DynatraceStatus") = status
		newRow("ClienteleAction") = action
		newRow("Impact") = impact
		newRow("AffectedUsers") = Me.TokenText(record("affectedUsers"))
		newRow("StartTimeUtc") = If(startUtc.HasValue, startUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), String.Empty)
		newRow("EndTimeUtc") = If(endUtc.HasValue, endUtc.Value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), String.Empty)
		newRow("StartTimeUnixMs") = If(startUtc.HasValue, startUtc.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), String.Empty)
		newRow("EndTimeUnixMs") = If(endUtc.HasValue, endUtc.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), String.Empty)
		newRow("AffectedEntityIds") = affectedEntityIds
		newRow("AffectedEntities") = affectedEntities
		newRow("RootCauseEntity") = rootCause
		newRow("RootCauseHostNames") = rootCauseHosts
		newRow("ImpactedHostIds") = hostIds
		newRow("ImpactedHostNames") = hostNames
		newRow("ImpactedIPAddresses") = ipAddresses
		newRow("ImpactedDnsNames") = dnsNames
		newRow("HostGroups") = hostGroups
		newRow("HostTags") = hostTags
		newRow("UnderMaintenance") = Me.TokenText(record("underMaintenance"))
		newRow("FrequentEvent") = Me.TokenText(record("frequentEvent"))
		newRow("ProblemUrl") = problemUrl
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

	Private Function JoinArray(ByVal token As JToken, ByVal separator As String) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		If token.Type <> JTokenType.Array Then Return Me.TokenText(token)
		Dim values As New List(Of String)()
		Dim seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
		For Each item As JToken In CType(token, JArray)
			Dim value As String = If(item.Type = JTokenType.Array, Me.JoinArray(item, separator), Me.TokenText(item))
			If Not String.IsNullOrWhiteSpace(value) AndAlso value <> "NO_HOST" AndAlso value <> "NO_ENTITY" AndAlso seen.Add(value) Then values.Add(value)
		Next
		Return String.Join(separator, values.ToArray())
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
