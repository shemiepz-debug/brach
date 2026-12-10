# Optional: only used if you create the Render service with Runtime = Docker.
# (The default Node runtime in render.yaml does not need this file.)
FROM node:22-alpine
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev
COPY . .
ENV NODE_ENV=production
EXPOSE 10000
CMD ["node", "server.js"]
