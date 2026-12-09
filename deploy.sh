#!/usr/bin/env bash
set -euo pipefail

# One-shot K3s Deployment Script for Fundoo Microservices
# Fixes containerd image caching by tagging every build with a unique version tag
# and importing directly into K3s's k8s.io namespace.

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$REPO_DIR"

BRANCH="${1:-feature/latest-fundoo-changes}"
TAG="v-$(git rev-parse --short HEAD 2>/dev/null || echo local)-$(date +%s)"

echo "=========================================="
echo " Deploying Fundoo Microservices ($TAG)"
echo " Branch: $BRANCH"
echo "=========================================="

# 1. Pull latest code if git remote is present
if git rev-parse --is-inside-work-tree >/dev/null 2>&1; then
  git fetch origin || true
  git checkout "$BRANCH" || true
  git pull origin "$BRANCH" || true
  TAG="v-$(git rev-parse --short HEAD)-$(date +%s)"
fi

# 2. Detect SigNoz OTel Collector endpoint in Kubernetes
OTLP_ENDPOINT="http://signoz-otel-collector:4317"
if sudo kubectl get svc signoz-otel-collector -n platform >/dev/null 2>&1; then
  OTLP_ENDPOINT="http://signoz-otel-collector.platform.svc.cluster.local:4317"
elif sudo kubectl get svc signoz-otel-collector -n default >/dev/null 2>&1; then
  OTLP_ENDPOINT="http://signoz-otel-collector.default.svc.cluster.local:4317"
fi
echo "Using OpenTelemetry OTLP endpoint: $OTLP_ENDPOINT"

# 2.5 Auto-detect Postgres password from running postgres pod so DB connections always match
PG_POD=$(sudo kubectl get pods --no-headers | awk '/postgres-deploy/{print $1; exit}' || true)
PG_PASS="admin123"
if [ -n "${PG_POD:-}" ]; then
  DETECTED_PASS=$(sudo kubectl exec "$PG_POD" -- printenv POSTGRES_PASSWORD 2>/dev/null || true)
  if [ -n "$DETECTED_PASS" ]; then
    PG_PASS="$DETECTED_PASS"
  fi
fi

# 3. Apply Kubernetes RBAC and Headless Service Discovery manifests
sudo kubectl apply -f k8s/rbac.yaml
sudo kubectl apply -f k8s/headless-discovery-services.yaml

# 4. Build, import into K3s (k8s.io namespace), and update each deployment
build_and_deploy() {
  local DEPLOY_NAME="$1"
  local IMAGE_REPO="$2"
  local PROJECT_PATH="$3"
  local FULL_IMAGE="${IMAGE_REPO}:${TAG}"

  echo ""
  echo ">>> Building $FULL_IMAGE ($PROJECT_PATH)..."
  sudo docker build --no-cache \
    --build-arg PROJECT_PATH="$PROJECT_PATH" \
    -t "$FULL_IMAGE" \
    -f "$REPO_DIR/Dockerfile" \
    "$REPO_DIR"

  echo ">>> Importing $FULL_IMAGE into K3s (k8s.io)..."
  sudo docker save "$FULL_IMAGE" | sudo k3s ctr --namespace k8s.io images import -

  local CONTAINER_NAME
  CONTAINER_NAME=$(sudo kubectl get deployment "$DEPLOY_NAME" -o jsonpath='{.spec.template.spec.containers[0].name}')

  echo ">>> Updating deployment/$DEPLOY_NAME (container: $CONTAINER_NAME)..."
  sudo kubectl set image "deployment/${DEPLOY_NAME}" "${CONTAINER_NAME}=${FULL_IMAGE}"
  sudo kubectl set env "deployment/${DEPLOY_NAME}" \
    ASPNETCORE_URLS="http://+:80;http://+:8080" \
    OTEL_EXPORTER_OTLP_ENDPOINT="$OTLP_ENDPOINT"

  # Auto-wire PostgreSQL connection strings (each API auto-creates its database on startup)
  if [ "$DEPLOY_NAME" = "user-deploy" ]; then
    sudo kubectl set env "deployment/${DEPLOY_NAME}" \
      "ConnectionStrings__DefaultConnection=Host=postgres-service;Port=5432;Database=FundooUserDb;Username=postgres;Password=${PG_PASS}"
  elif [ "$DEPLOY_NAME" = "notes-deploy" ]; then
    sudo kubectl set env "deployment/${DEPLOY_NAME}" \
      "ConnectionStrings__NotesDb=Host=postgres-service;Port=5432;Database=fundoo_notes;Username=postgres;Password=${PG_PASS}"
  fi

  # Force pullPolicy IfNotPresent so K3s never tries Docker Hub for local unique tags
  sudo kubectl patch deployment "$DEPLOY_NAME" --type='json' \
    -p='[{"op": "replace", "path": "/spec/template/spec/containers/0/imagePullPolicy", "value": "IfNotPresent"}]' || true
}

build_and_deploy "user-deploy"         "prashansakumari/fundoo-user"         "Fundoo.User.Api/Fundoo.User.Api.csproj"
build_and_deploy "notes-deploy"        "prashansakumari/fundoo-notes"        "Fundoo.Notes.Api/Fundoo.Notes.Api.csproj"
build_and_deploy "notification-deploy" "prashansakumari/fundoo-notification" "Fundoo.Notification.Api/Fundoo.Notification.Api.csproj"
build_and_deploy "gateway-deploy"      "prashansakumari/fundoo-gateway"      "WebApplication1/Fundoo.ApiGateway.csproj"

echo ""
echo ">>> Waiting for rollouts to finish..."
sudo kubectl rollout status deployment/user-deploy --timeout=180s
sudo kubectl rollout status deployment/notes-deploy --timeout=180s
sudo kubectl rollout status deployment/notification-deploy --timeout=180s
sudo kubectl rollout status deployment/gateway-deploy --timeout=180s

echo ""
echo ">>> Current Pods:"
sudo kubectl get pods

echo ""
echo ">>> Verifying Gateway Health & Service Discovery:"
curl -s http://localhost:30080/health || true
echo ""
echo "Deployment complete with tag: $TAG"
