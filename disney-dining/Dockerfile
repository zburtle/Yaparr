FROM node:22-alpine
WORKDIR /app
COPY package.json server.js restaurants.js ./
COPY public ./public
ENV DATA_FILE=/data/party.json
RUN mkdir /data && chown node /data
VOLUME /data
USER node
EXPOSE 3000
CMD ["node", "server.js"]
