# Monitoring & observability notes
#
# Both EpisodeAlert.API and EpisodeAlert.Worker emit structured logs via Serilog to stdout.
# Health endpoints:
#   - API:    http://localhost:5080/health/live , http://localhost:5080/health/ready
#   - Worker: http://localhost:5090/health/live , http://localhost:5090/health/ready
#
# To ship container logs into Grafana Loki in production, run Promtail or Alloy against the Docker
# socket and filter by container labels `com.docker.compose.project=episodealert`.
