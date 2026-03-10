#!/bin/bash
# Azure Container Apps Deployment Script
# Run once to set up all resources. Re-run to redeploy after code changes.
#
# Prerequisites:
#   az login
#   az extension add --name containerapp

set -e

# ── Configuration ──────────────────────────────────────────────────────────
RESOURCE_GROUP="rg-ezoom-codegen"
LOCATION="centralindia"            # Central India (Pune)
ACR_NAME="ezoomcodegen"            # Must be globally unique, lowercase, no hyphens
CONTAINER_APP_NAME="jira-codegen"
ENVIRONMENT_NAME="env-jira-codegen"

# ── Step 1: Create Resource Group ──────────────────────────────────────────
echo "Creating resource group..."
az group create --name $RESOURCE_GROUP --location $LOCATION

# ── Step 2: Create Azure Container Registry ────────────────────────────────
echo "Creating container registry..."
az acr create \
  --resource-group $RESOURCE_GROUP \
  --name $ACR_NAME \
  --sku Basic \
  --admin-enabled true

# ── Step 3: Build & Push Docker Image ─────────────────────────────────────
echo "Building and pushing Docker image..."
az acr build \
  --registry $ACR_NAME \
  --image jira-codegen:latest \
  --file Dockerfile \
  .

# ── Step 4: Create Container Apps Environment ──────────────────────────────
echo "Creating Container Apps environment..."
az containerapp env create \
  --name $ENVIRONMENT_NAME \
  --resource-group $RESOURCE_GROUP \
  --location $LOCATION

# ── Step 5: Get ACR credentials ────────────────────────────────────────────
ACR_SERVER="${ACR_NAME}.azurecr.io"
ACR_PASSWORD=$(az acr credential show --name $ACR_NAME --query "passwords[0].value" -o tsv)

# ── Step 6: Deploy Container App ───────────────────────────────────────────
echo "Deploying container app..."
az containerapp create \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --environment $ENVIRONMENT_NAME \
  --image "${ACR_SERVER}/jira-codegen:latest" \
  --registry-server $ACR_SERVER \
  --registry-username $ACR_NAME \
  --registry-password $ACR_PASSWORD \
  --target-port 8080 \
  --ingress external \
  --min-replicas 0 \
  --max-replicas 2 \
  --cpu 0.5 \
  --memory 1.0Gi \
  --secrets \
    "jira-token=${JIRA_API_TOKEN}" \
    "claude-key=${CLAUDE_API_KEY}" \
    "github-pat=${GITHUB_PAT}" \
    "webhook-secret=${JIRA_WEBHOOK_SECRET}" \
  --env-vars \
    "ASPNETCORE_ENVIRONMENT=Production" \
    "Jira__BaseUrl=https://niluniverse.atlassian.net" \
    "Jira__Username=niluniverse@gmail.com" \
    "Jira__ApiToken=secretref:jira-token" \
    "Jira__ProjectKey=EB" \
    "Jira__TriggerStatus=In Progress" \
    "Jira__WebhookSecret=secretref:webhook-secret" \
    "Claude__ApiKey=secretref:claude-key" \
    "Claude__Model=claude-sonnet-4-6" \
    "Git__Provider=GitHub" \
    "Git__PersonalAccessToken=secretref:github-pat" \
    "Git__Organization=niluniverse" \
    "Git__Repository=EZoomBikes" \
    "Git__DefaultBranch=main" \
    "MCP__Enabled=true" \
    "MCP__Servers__jira-local__EnvironmentVariables__JIRA_URL=https://niluniverse.atlassian.net" \
    "MCP__Servers__jira-local__EnvironmentVariables__JIRA_USERNAME=niluniverse@gmail.com" \
    "MCP__Servers__jira-local__EnvironmentVariables__JIRA_API_TOKEN=secretref:jira-token" \
    "MCP__Servers__github__EnvironmentVariables__GITHUB_PERSONAL_ACCESS_TOKEN=secretref:github-pat"

# ── Step 7: Get the public URL ─────────────────────────────────────────────
APP_URL=$(az containerapp show \
  --name $CONTAINER_APP_NAME \
  --resource-group $RESOURCE_GROUP \
  --query "properties.configuration.ingress.fqdn" -o tsv)

echo ""
echo "Deployment complete!"
echo ""
echo "App URL:       https://${APP_URL}"
echo "Health check:  https://${APP_URL}/health"
echo "Jira Webhook:  https://${APP_URL}/api/webhook/jira"
echo ""
echo "Set this as your Jira webhook URL."
