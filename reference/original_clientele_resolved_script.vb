Option Strict On
Option Compare Binary

Imports System
Imports System.Text
Imports System.Data
Imports System.Collections
Imports System.Collections.Generic
Imports System.Net
Imports System.Net.Http
Imports Newtonsoft.Json
Imports Newtonsoft.Json.Linq

' ADDITIONAL REFERENCES REQUIRED: System.Net.Http.dll, Newtonsoft.Json.dll, System.Core.dll
'
' Clientele ITSM transformation script for Dynatrace Problems API v2 - FULL INSPECTION VERSION.
' The transformation retrieves open and recently resolved P1/P2 problems from the last 15 minutes.
' Clientele should use ExternalID (Dynatrace problemId) as the unique matching key.

Public Class TransformationScript

	Public Sub Transform(ByVal dt As System.Data.DataTable, ByVal additionalArguments As SortedList)

		System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12

		' These defaults can be overridden by transformation additional arguments with the same names.
		Dim dynatraceBaseUrl As String = Me.GetArgument(additionalArguments, "DynatraceBaseUrl", "https://cgw07476.live.dynatrace.com")
		Dim apiToken As String = "<REDACTED-REVOKED-TOKEN>"
		Dim openFrom As String = Me.GetArgument(additionalArguments, "OpenFrom", "now-15m")
		Dim resolvedFrom As String = Me.GetArgument(additionalArguments, "ResolvedFrom", "now-15m")
		Dim addJson As Boolean = Me.GetBooleanArgument(additionalArguments, "AddJson", True)
		Dim lookupEntityDetails As Boolean = Me.GetBooleanArgument(additionalArguments, "LookupEntityDetails", True)
		Dim useTokenInQueryString As Boolean = Me.GetBooleanArgument(additionalArguments, "UseTokenInQueryString", True)

		If String.IsNullOrWhiteSpace(dynatraceBaseUrl) Then Throw New ApplicationException("DynatraceBaseUrl has not been configured.")
		If String.IsNullOrWhiteSpace(apiToken) Then Throw New ApplicationException("DynatraceApiToken has not been configured.")

		dynatraceBaseUrl = dynatraceBaseUrl.Trim().TrimEnd("/"c)

		dt.Columns.Clear()
		dt.Rows.Clear()
		dt.Columns.Add("SourceSystem")
		dt.Columns.Add("ExternalID")
		dt.Columns.Add("ExternalReference")
		dt.Columns.Add("Summary")
		dt.Columns.Add("Severity")
		dt.Columns.Add("SuggestedPriority")
		dt.Columns.Add("DynatraceStatus")
		dt.Columns.Add("ClienteleAction")
		dt.Columns.Add("Impact")
		dt.Columns.Add("ApplicationName")
		dt.Columns.Add("ApplicationEntityID")
		dt.Columns.Add("ApplicationEntityType")
		dt.Columns.Add("ApplicationTags")
		dt.Columns.Add("ApplicationManagementZones")
		dt.Columns.Add("ApplicationProperties")
		dt.Columns.Add("ApplicationFromRelationships")
		dt.Columns.Add("ApplicationToRelationships")
		dt.Columns.Add("ApplicationEntityJson")
		dt.Columns.Add("EntityLookupError")
		dt.Columns.Add("StartTimeUtc")
		dt.Columns.Add("EndTimeUtc")
		dt.Columns.Add("StartTimeUnixMs")
		dt.Columns.Add("EndTimeUnixMs")
		dt.Columns.Add("AffectedEntities")
		dt.Columns.Add("ImpactedEntities")
		dt.Columns.Add("RootCauseEntity")
		dt.Columns.Add("EvidenceDetails")
		dt.Columns.Add("ImpactAnalysis")
		dt.Columns.Add("RecentComments")
		dt.Columns.Add("ManagementZones")
		dt.Columns.Add("ProblemEntityTags")
		dt.Columns.Add("ProblemFilters")
		dt.Columns.Add("LinkedProblemID")
		dt.Columns.Add("LinkedProblemReference")
		dt.Columns.Add("KubernetesClusterNames")
		dt.Columns.Add("KubernetesClusterUIDs")
		dt.Columns.Add("KubernetesNamespaces")
		dt.Columns.Add("ProblemUrl")
		dt.Columns.Add("TicketNotes")
		If addJson Then dt.Columns.Add("Json")

		Using httpClient As New HttpClient()
			httpClient.Timeout = TimeSpan.FromSeconds(120)
			If Not useTokenInQueryString Then httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Api-Token " + apiToken)
			httpClient.DefaultRequestHeaders.Accept.Add(New System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"))

			Dim processedProblemIds As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
			Me.RetrieveProblems(dt, httpClient, dynatraceBaseUrl, apiToken, useTokenInQueryString, "OPEN", openFrom, addJson, lookupEntityDetails, processedProblemIds)
			Me.RetrieveProblems(dt, httpClient, dynatraceBaseUrl, apiToken, useTokenInQueryString, "CLOSED", resolvedFrom, addJson, lookupEntityDetails, processedProblemIds)
		End Using

		dt.AcceptChanges()
	End Sub

	Private Sub RetrieveProblems(ByVal dt As DataTable, ByVal httpClient As HttpClient, ByVal dynatraceBaseUrl As String, ByVal apiToken As String, ByVal useTokenInQueryString As Boolean, ByVal problemStatus As String, ByVal fromValue As String, ByVal addJson As Boolean, ByVal lookupEntityDetails As Boolean, ByVal processedProblemIds As HashSet(Of String))
		Dim problemsUrl As String = dynatraceBaseUrl + "/api/v2/problems"
		Dim fields As String = "evidenceDetails,impactAnalysis,recentComments"
		Dim selector As String = "status(""" + problemStatus.ToLowerInvariant() + """),severityLevel(""AVAILABILITY"",""ERROR"",""RESOURCE_CONTENTION"",""PERFORMANCE"",""MONITORING_UNAVAILABLE"")"
		Dim nextLink As String = problemsUrl + "?pageSize=10&from=" + Uri.EscapeDataString(fromValue) + "&problemSelector=" + Uri.EscapeDataString(selector) + "&fields=" + Uri.EscapeDataString(fields)
		If useTokenInQueryString Then nextLink = nextLink + "&api-token=" + Uri.EscapeDataString(apiToken)

		Do
			Dim response As HttpResponseMessage = httpClient.GetAsync(nextLink).Result
			Dim content As String = response.Content.ReadAsStringAsync().Result
			Dim statusCode As Integer = CType(response.StatusCode, Integer)

			If Not response.IsSuccessStatusCode Then Throw New ApplicationException("ERROR calling Dynatrace Problems API (status code): " + statusCode.ToString() + " - " + response.ReasonPhrase + ". " + content)

			Dim page As JObject = JObject.Parse(content)
			Dim problemsToken As JToken = page("problems")

			If problemsToken IsNot Nothing AndAlso problemsToken.Type = JTokenType.Array Then
				For Each problem As JToken In CType(problemsToken, JArray)
					Dim problemId As String = Me.TokenText(problem("problemId"))
					If Not String.IsNullOrEmpty(problemId) AndAlso processedProblemIds.Add(problemId) Then Me.AddProblemRow(dt, problem, httpClient, dynatraceBaseUrl, apiToken, useTokenInQueryString, addJson, lookupEntityDetails)
				Next
			End If

			Dim nextPageKey As String = Me.TokenText(page("nextPageKey"))
			If String.IsNullOrEmpty(nextPageKey) Then
				nextLink = String.Empty
			Else
				nextLink = problemsUrl + "?nextPageKey=" + Uri.EscapeDataString(nextPageKey) + "&fields=" + Uri.EscapeDataString(fields)
				If useTokenInQueryString Then nextLink = nextLink + "&api-token=" + Uri.EscapeDataString(apiToken)
			End If
		Loop Until String.IsNullOrEmpty(nextLink)
	End Sub

	Private Sub AddProblemRow(ByVal dt As DataTable, ByVal problem As JToken, ByVal httpClient As HttpClient, ByVal dynatraceBaseUrl As String, ByVal apiToken As String, ByVal useTokenInQueryString As Boolean, ByVal addJson As Boolean, ByVal lookupEntityDetails As Boolean)
		Dim problemId As String = Me.TokenText(problem("problemId"))
		Dim displayId As String = Me.TokenText(problem("displayId"))
		Dim title As String = Me.TokenText(problem("title"))
		Dim severity As String = Me.TokenText(problem("severityLevel"))
		Dim suggestedPriority As String = Me.MapPriority(severity)
		If suggestedPriority <> "P1" AndAlso suggestedPriority <> "P2" Then Return
		Dim status As String = Me.TokenText(problem("status"))
		Dim impact As String = Me.TokenText(problem("impactLevel"))
		Dim applicationName As String = Me.GetApplicationNames(problem)
		Dim applicationEntityID As String = String.Empty
		Dim applicationEntityType As String = String.Empty
		Dim applicationTags As String = String.Empty
		Dim applicationManagementZones As String = String.Empty
		Dim applicationProperties As String = String.Empty
		Dim applicationFromRelationships As String = String.Empty
		Dim applicationToRelationships As String = String.Empty
		Dim applicationEntityJson As String = String.Empty
		Dim entityLookupError As String = String.Empty
		Me.GetApplicationEntityDetails(problem, httpClient, dynatraceBaseUrl, apiToken, useTokenInQueryString, lookupEntityDetails, applicationName, applicationEntityID, applicationEntityType, applicationTags, applicationManagementZones, applicationProperties, applicationFromRelationships, applicationToRelationships, applicationEntityJson, entityLookupError)
		Dim startTimeUnixMs As Long = Me.TokenLong(problem("startTime"), -1L)
		Dim endTimeUnixMs As Long = Me.TokenLong(problem("endTime"), -1L)
		Dim affectedEntities As String = Me.FormatEntities(problem("affectedEntities"))
		Dim impactedEntities As String = Me.FormatEntities(problem("impactedEntities"))
		Dim rootCauseEntity As String = Me.FormatEntity(problem("rootCauseEntity"))
		Dim evidenceDetails As String = Me.FormatEvidence(problem("evidenceDetails"))
		Dim impactAnalysis As String = Me.FormatImpacts(problem("impactAnalysis"))
		Dim recentComments As String = Me.FormatComments(problem("recentComments"))
		Dim managementZones As String = Me.FormatNamedItems(problem("managementZones"))
		Dim problemEntityTags As String = Me.FormatTags(problem("entityTags"))
		Dim problemFilters As String = Me.FormatNamedItems(problem("problemFilters"))
		Dim linkedProblemID As String = Me.TokenText(problem.SelectToken("linkedProblemInfo.problemId"))
		Dim linkedProblemReference As String = Me.TokenText(problem.SelectToken("linkedProblemInfo.displayId"))
		Dim kubernetesClusterNames As String = Me.FormatStringArray(problem("k8s.cluster.name"))
		Dim kubernetesClusterUIDs As String = Me.FormatStringArray(problem("k8s.cluster.uid"))
		Dim kubernetesNamespaces As String = Me.FormatStringArray(problem("k8s.namespace.name"))
		Dim action As String = If(String.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase), "RESOLVE", "CREATE_OR_UPDATE")
		Dim problemUrl As String = dynatraceBaseUrl + "/ui/apps/dynatrace.classic.problems/#problems/problemdetails;pid=" + Uri.EscapeDataString(problemId)
		Dim ticketNotes As String = Me.BuildTicketNotes(displayId, severity, impact, status, applicationName, affectedEntities, impactedEntities, rootCauseEntity, evidenceDetails, impactAnalysis, recentComments, problemUrl)

		Dim newRow As DataRow = dt.NewRow()
		newRow("SourceSystem") = "Dynatrace"
		newRow("ExternalID") = problemId
		newRow("ExternalReference") = displayId
		newRow("Summary") = title
		newRow("Severity") = severity
		newRow("SuggestedPriority") = suggestedPriority
		newRow("DynatraceStatus") = status
		newRow("ClienteleAction") = action
		newRow("Impact") = impact
		newRow("ApplicationName") = applicationName
		newRow("ApplicationEntityID") = applicationEntityID
		newRow("ApplicationEntityType") = applicationEntityType
		newRow("ApplicationTags") = applicationTags
		newRow("ApplicationManagementZones") = applicationManagementZones
		newRow("ApplicationProperties") = applicationProperties
		newRow("ApplicationFromRelationships") = applicationFromRelationships
		newRow("ApplicationToRelationships") = applicationToRelationships
		newRow("ApplicationEntityJson") = applicationEntityJson
		newRow("EntityLookupError") = entityLookupError
		newRow("StartTimeUtc") = Me.UnixMillisecondsToUtcText(startTimeUnixMs)
		newRow("EndTimeUtc") = Me.UnixMillisecondsToUtcText(endTimeUnixMs)
		newRow("StartTimeUnixMs") = If(startTimeUnixMs >= 0L, startTimeUnixMs.ToString(), String.Empty)
		newRow("EndTimeUnixMs") = If(endTimeUnixMs >= 0L, endTimeUnixMs.ToString(), String.Empty)
		newRow("AffectedEntities") = affectedEntities
		newRow("ImpactedEntities") = impactedEntities
		newRow("RootCauseEntity") = rootCauseEntity
		newRow("EvidenceDetails") = evidenceDetails
		newRow("ImpactAnalysis") = impactAnalysis
		newRow("RecentComments") = recentComments
		newRow("ManagementZones") = managementZones
		newRow("ProblemEntityTags") = problemEntityTags
		newRow("ProblemFilters") = problemFilters
		newRow("LinkedProblemID") = linkedProblemID
		newRow("LinkedProblemReference") = linkedProblemReference
		newRow("KubernetesClusterNames") = kubernetesClusterNames
		newRow("KubernetesClusterUIDs") = kubernetesClusterUIDs
		newRow("KubernetesNamespaces") = kubernetesNamespaces
		newRow("ProblemUrl") = problemUrl
		newRow("TicketNotes") = ticketNotes
		If addJson Then newRow("Json") = problem.ToString(Formatting.None)
		dt.Rows.Add(newRow)
	End Sub

	Private Function MapPriority(ByVal severity As String) As String
		Select Case severity.ToUpperInvariant()
			Case "AVAILABILITY"
				Return "P1"
			Case "ERROR"
				Return "P2"
			Case "RESOURCE_CONTENTION"
				Return "P2"
			Case "PERFORMANCE"
				Return "P2"
			Case "MONITORING_UNAVAILABLE"
				Return "P2"
			Case "CUSTOM_ALERT"
				Return "P3"
			Case "INFO"
				Return "P4"
			Case Else
				Return "P3"
		End Select
	End Function

	Private Function BuildTicketNotes(ByVal displayId As String, ByVal severity As String, ByVal impact As String, ByVal status As String, ByVal applicationName As String, ByVal affectedEntities As String, ByVal impactedEntities As String, ByVal rootCauseEntity As String, ByVal evidenceDetails As String, ByVal impactAnalysis As String, ByVal recentComments As String, ByVal problemUrl As String) As String
		Dim notes As New StringBuilder()
		notes.AppendLine("Dynatrace problem: " + displayId)
		notes.AppendLine("Status: " + status)
		notes.AppendLine("Severity: " + severity)
		notes.AppendLine("Impact: " + impact)
		If Not String.IsNullOrEmpty(applicationName) Then notes.AppendLine("Application: " + applicationName)
		If Not String.IsNullOrEmpty(rootCauseEntity) Then notes.AppendLine("Root cause: " + rootCauseEntity)
		If Not String.IsNullOrEmpty(affectedEntities) Then notes.AppendLine("Affected entities: " + affectedEntities)
		If Not String.IsNullOrEmpty(impactedEntities) Then notes.AppendLine("Impacted entities: " + impactedEntities)
		If Not String.IsNullOrEmpty(evidenceDetails) Then notes.AppendLine("Evidence: " + evidenceDetails)
		If Not String.IsNullOrEmpty(impactAnalysis) Then notes.AppendLine("Impact analysis: " + impactAnalysis)
		If Not String.IsNullOrEmpty(recentComments) Then notes.AppendLine("Recent comments: " + recentComments)
		notes.AppendLine("Dynatrace URL: " + problemUrl)
		Return notes.ToString().Trim()
	End Function

	Private Function GetApplicationNames(ByVal problem As JToken) As String
		Dim applicationNames As New List(Of String)()
		Dim foundNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
		Me.AddApplicationNamesFromEntities(problem("affectedEntities"), applicationNames, foundNames)
		Me.AddApplicationNamesFromEntities(problem("impactedEntities"), applicationNames, foundNames)
		Me.AddApplicationNameFromEntity(problem("rootCauseEntity"), applicationNames, foundNames)
		Me.AddApplicationNamesFromImpactAnalysis(problem("impactAnalysis"), applicationNames, foundNames)
		Return String.Join("; ", applicationNames.ToArray())
	End Function

	Private Sub GetApplicationEntityDetails(ByVal problem As JToken, ByVal httpClient As HttpClient, ByVal dynatraceBaseUrl As String, ByVal apiToken As String, ByVal useTokenInQueryString As Boolean, ByVal lookupEntityDetails As Boolean, ByRef applicationName As String, ByRef applicationEntityID As String, ByRef applicationEntityType As String, ByRef applicationTags As String, ByRef applicationManagementZones As String, ByRef applicationProperties As String, ByRef applicationFromRelationships As String, ByRef applicationToRelationships As String, ByRef applicationEntityJson As String, ByRef entityLookupError As String)
		Dim applicationEntities As List(Of JToken) = Me.GetApplicationEntities(problem)
		Dim names As New List(Of String)()
		Dim ids As New List(Of String)()
		Dim types As New List(Of String)()
		Dim tags As New List(Of String)()
		Dim zones As New List(Of String)()
		Dim properties As New List(Of String)()
		Dim fromRelationships As New List(Of String)()
		Dim toRelationships As New List(Of String)()
		Dim entityJson As New List(Of String)()
		Dim errors As New List(Of String)()
		Dim foundNames As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)

		For Each entity As JToken In applicationEntities
			Dim entityID As String = Me.TokenText(entity.SelectToken("entityId.id"))
			Dim entityType As String = Me.TokenText(entity.SelectToken("entityId.type"))
			Dim entityName As String = Me.TokenText(entity("name"))
			If Not String.IsNullOrWhiteSpace(entityName) AndAlso foundNames.Add(entityName) Then names.Add(entityName)
			If Not String.IsNullOrWhiteSpace(entityID) Then ids.Add(entityID)
			If Not String.IsNullOrWhiteSpace(entityType) Then types.Add(entityType)

			If lookupEntityDetails AndAlso Not String.IsNullOrWhiteSpace(entityID) Then
				Try
					Dim entityUrl As String = dynatraceBaseUrl + "/api/v2/entities/" + Uri.EscapeDataString(entityID)
					If useTokenInQueryString Then entityUrl = entityUrl + "?api-token=" + Uri.EscapeDataString(apiToken)
					Dim response As HttpResponseMessage = httpClient.GetAsync(entityUrl).Result
					Dim content As String = response.Content.ReadAsStringAsync().Result
					If response.IsSuccessStatusCode Then
						Dim detail As JObject = JObject.Parse(content)
						Dim displayName As String = Me.TokenText(detail("displayName"))
						If Not String.IsNullOrWhiteSpace(displayName) AndAlso foundNames.Add(displayName) Then names.Add(displayName)
						Dim tagText As String = Me.FormatTags(detail("tags"))
						Dim zoneText As String = Me.FormatNamedItems(detail("managementZones"))
						If Not String.IsNullOrWhiteSpace(tagText) Then tags.Add(entityID + ": " + tagText)
						If Not String.IsNullOrWhiteSpace(zoneText) Then zones.Add(entityID + ": " + zoneText)
						If detail("properties") IsNot Nothing Then properties.Add(entityID + ": " + detail("properties").ToString(Formatting.None))
						If detail("fromRelationships") IsNot Nothing Then fromRelationships.Add(entityID + ": " + detail("fromRelationships").ToString(Formatting.None))
						If detail("toRelationships") IsNot Nothing Then toRelationships.Add(entityID + ": " + detail("toRelationships").ToString(Formatting.None))
						entityJson.Add(content)
					Else
						errors.Add(entityID + " - HTTP " + CType(response.StatusCode, Integer).ToString() + " " + response.ReasonPhrase + ": " + content)
					End If
				Catch ex As Exception
					errors.Add(entityID + " - " + ex.Message)
				End Try
			End If
		Next

		If names.Count > 0 Then applicationName = String.Join("; ", names.ToArray())
		applicationEntityID = String.Join("; ", ids.ToArray())
		applicationEntityType = String.Join("; ", types.ToArray())
		applicationTags = String.Join(Environment.NewLine, tags.ToArray())
		applicationManagementZones = String.Join(Environment.NewLine, zones.ToArray())
		applicationProperties = String.Join(Environment.NewLine, properties.ToArray())
		applicationFromRelationships = String.Join(Environment.NewLine, fromRelationships.ToArray())
		applicationToRelationships = String.Join(Environment.NewLine, toRelationships.ToArray())
		applicationEntityJson = String.Join(Environment.NewLine, entityJson.ToArray())
		entityLookupError = String.Join(Environment.NewLine, errors.ToArray())
	End Sub

	Private Function GetApplicationEntities(ByVal problem As JToken) As List(Of JToken)
		Dim entities As New List(Of JToken)()
		Dim foundIDs As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
		Me.AddApplicationEntities(problem("affectedEntities"), entities, foundIDs)
		Me.AddApplicationEntities(problem("impactedEntities"), entities, foundIDs)
		Me.AddApplicationEntity(problem("rootCauseEntity"), entities, foundIDs)
		Dim impactAnalysis As JToken = problem("impactAnalysis")
		If impactAnalysis IsNot Nothing AndAlso impactAnalysis.Type <> JTokenType.Null Then
			Dim impacts As JToken = impactAnalysis("impacts")
			If impacts IsNot Nothing AndAlso impacts.Type = JTokenType.Array Then
				For Each impact As JToken In CType(impacts, JArray)
					Me.AddApplicationEntity(impact("impactedEntity"), entities, foundIDs)
				Next
			End If
		End If
		Return entities
	End Function

	Private Sub AddApplicationEntities(ByVal token As JToken, ByVal entities As List(Of JToken), ByVal foundIDs As HashSet(Of String))
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return
		For Each entity As JToken In CType(token, JArray)
			Me.AddApplicationEntity(entity, entities, foundIDs)
		Next
	End Sub

	Private Sub AddApplicationEntity(ByVal token As JToken, ByVal entities As List(Of JToken), ByVal foundIDs As HashSet(Of String))
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return
		Dim entityType As String = Me.TokenText(token.SelectToken("entityId.type"))
		Dim entityID As String = Me.TokenText(token.SelectToken("entityId.id"))
		If entityType.IndexOf("APPLICATION", StringComparison.OrdinalIgnoreCase) < 0 Then Return
		Dim uniqueKey As String = If(String.IsNullOrWhiteSpace(entityID), Me.TokenText(token("name")), entityID)
		If Not String.IsNullOrWhiteSpace(uniqueKey) AndAlso foundIDs.Add(uniqueKey) Then entities.Add(token)
	End Sub

	Private Sub AddApplicationNamesFromEntities(ByVal token As JToken, ByVal applicationNames As List(Of String), ByVal foundNames As HashSet(Of String))
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return
		For Each entity As JToken In CType(token, JArray)
			Me.AddApplicationNameFromEntity(entity, applicationNames, foundNames)
		Next
	End Sub

	Private Sub AddApplicationNamesFromImpactAnalysis(ByVal token As JToken, ByVal applicationNames As List(Of String), ByVal foundNames As HashSet(Of String))
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return
		Dim impacts As JToken = token("impacts")
		If impacts Is Nothing OrElse impacts.Type <> JTokenType.Array Then Return
		For Each impact As JToken In CType(impacts, JArray)
			Me.AddApplicationNameFromEntity(impact("impactedEntity"), applicationNames, foundNames)
		Next
	End Sub

	Private Sub AddApplicationNameFromEntity(ByVal token As JToken, ByVal applicationNames As List(Of String), ByVal foundNames As HashSet(Of String))
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return
		Dim entityType As String = Me.TokenText(token.SelectToken("entityId.type"))
		Dim entityName As String = Me.TokenText(token("name"))
		If entityType.IndexOf("APPLICATION", StringComparison.OrdinalIgnoreCase) < 0 Then Return
		If String.IsNullOrWhiteSpace(entityName) Then Return
		If foundNames.Add(entityName) Then applicationNames.Add(entityName)
	End Sub

	Private Function FormatEntities(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each entity As JToken In CType(token, JArray)
			Dim value As String = Me.FormatEntity(entity)
			If Not String.IsNullOrEmpty(value) Then values.Add(value)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatEntity(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim name As String = Me.TokenText(token("name"))
		Dim entityType As String = Me.TokenText(token.SelectToken("entityId.type"))
		Dim entityId As String = Me.TokenText(token.SelectToken("entityId.id"))
		If String.IsNullOrEmpty(name) Then name = entityId
		If String.IsNullOrEmpty(entityType) Then Return name
		If String.IsNullOrEmpty(name) Then Return entityType
		Return name + " [" + entityType + ":" + entityId + "]"
	End Function

	Private Function FormatEvidence(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim details As JToken = token("details")
		If details Is Nothing OrElse details.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each evidence As JToken In CType(details, JArray)
			Dim displayName As String = Me.TokenText(evidence("displayName"))
			Dim evidenceType As String = Me.TokenText(evidence("evidenceType"))
			Dim entity As String = Me.FormatEntity(evidence("entity"))
			Dim rootCauseRelevant As String = Me.TokenText(evidence("rootCauseRelevant"))
			Dim value As String = displayName
			If Not String.IsNullOrEmpty(evidenceType) Then value = value + " (" + evidenceType + ")"
			If Not String.IsNullOrEmpty(entity) Then value = value + " - " + entity
			If String.Equals(rootCauseRelevant, "True", StringComparison.OrdinalIgnoreCase) Then value = value + " [Root cause relevant]"
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatImpacts(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim impacts As JToken = token("impacts")
		If impacts Is Nothing OrElse impacts.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each impact As JToken In CType(impacts, JArray)
			Dim impactType As String = Me.TokenText(impact("impactType"))
			Dim entity As String = Me.FormatEntity(impact("impactedEntity"))
			Dim users As String = Me.TokenText(impact("estimatedAffectedUsers"))
			Dim value As String = impactType
			If Not String.IsNullOrEmpty(entity) Then value = value + " - " + entity
			If Not String.IsNullOrEmpty(users) Then value = value + " - estimated users: " + users
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatComments(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim comments As JToken = token("comments")
		If comments Is Nothing OrElse comments.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each comment As JToken In CType(comments, JArray)
			Dim author As String = Me.TokenText(comment("authorName"))
			Dim commentText As String = Me.TokenText(comment("content"))
			Dim createdAt As String = Me.UnixMillisecondsToUtcText(Me.TokenLong(comment("createdAtTimestamp"), -1L))
			Dim value As String = commentText
			If Not String.IsNullOrEmpty(author) Then value = author + ": " + value
			If Not String.IsNullOrEmpty(createdAt) Then value = "[" + createdAt + "] " + value
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatNamedItems(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each item As JToken In CType(token, JArray)
			Dim name As String = Me.TokenText(item("name"))
			If Not String.IsNullOrEmpty(name) Then values.Add(name)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatTags(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each item As JToken In CType(token, JArray)
			Dim text As String = Me.TokenText(item("stringRepresentation"))
			If String.IsNullOrWhiteSpace(text) Then
				Dim key As String = Me.TokenText(item("key"))
				Dim value As String = Me.TokenText(item("value"))
				text = key
				If Not String.IsNullOrWhiteSpace(value) Then text = text + ":" + value
			End If
			If Not String.IsNullOrWhiteSpace(text) Then values.Add(text)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatStringArray(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each item As JToken In CType(token, JArray)
			Dim value As String = Me.TokenText(item)
			If Not String.IsNullOrWhiteSpace(value) Then values.Add(value)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function TokenText(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Return token.ToString()
	End Function

	Private Function TokenLong(ByVal token As JToken, ByVal defaultValue As Long) As Long
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return defaultValue
		Dim value As Long = defaultValue
		If Long.TryParse(token.ToString(), value) Then Return value
		Return defaultValue
	End Function

	Private Function UnixMillisecondsToUtcText(ByVal milliseconds As Long) As String
		If milliseconds < 0L Then Return String.Empty
		Return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss")
	End Function

	Private Function GetArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As String) As String
		If additionalArguments IsNot Nothing AndAlso additionalArguments.ContainsKey(argumentName) AndAlso additionalArguments(argumentName) IsNot Nothing Then Return Convert.ToString(additionalArguments(argumentName)).Trim()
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
